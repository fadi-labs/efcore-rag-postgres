using System.Data;
using System.Data.Common;

using EFCore.Rag.Postgres.Internal.Model;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

using Npgsql;

using Pgvector;

namespace EFCore.Rag.Postgres.Internal.Indexing;

// Writes one row's chunks and state in one transaction. Plain SQL, so that nothing stays in the change tracker
// between retries. Values are always parameters, converted by the column's type mapping, so that value converters
// on the key apply.
internal sealed class RagIndexStore
{
    private readonly DbContext _context;
    private readonly Table _source;
    private readonly Table _chunks;
    private readonly Table _state;

    public RagIndexStore(DbContext context, IEntityType source)
    {
        _context = context;
        var sql = context.GetService<ISqlGenerationHelper>();
        _source = new Table(sql, source);
        _chunks = new Table(sql, context.Model.FindEntityType(RagModelBuilder.ChunkName(source))!);
        _state = new Table(sql, context.Model.FindEntityType(RagModelBuilder.StateName(source))!);
        SourceKeyName = source.FindPrimaryKey()!.Properties[0].Name;
    }

    private string SourceKeyName { get; }

    // Returns false, and writes nothing, if the row was deleted or isUnchanged says its text changed.
    public async Task<bool> SaveAsync(
        object key,
        string hash,
        string model,
        IReadOnlyList<(string Text, ReadOnlyMemory<float> Vector)> chunks,
        Func<CancellationToken, Task<bool>> isUnchanged,
        CancellationToken cancellationToken)
    {
        try
        {
            // The strategy repeats the whole transaction, as EnableRetryOnFailure requires.
            return await _context.Database.CreateExecutionStrategy()
                .ExecuteAsync(
                    async token =>
                    {
                        _context.ChangeTracker.Clear();
                        var transaction = await _context.Database
                            .BeginTransactionAsync(IsolationLevel.ReadCommitted, token)
                            .ConfigureAwait(false);
                        await using (transaction.ConfigureAwait(false))
                        {
                            if (!await LockSourceAsync(key, token).ConfigureAwait(false))
                            {
                                return false;
                            }

                            await SaveStateAsync(key, hash, model, token).ConfigureAwait(false);
                            if (!await isUnchanged(token).ConfigureAwait(false))
                            {
                                // Disposing the transaction rolls it back.
                                return false;
                            }

                            await ReplaceChunksAsync(key, model, chunks, token).ConfigureAwait(false);
                            await transaction.CommitAsync(token).ConfigureAwait(false);
                            return true;
                        }
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            // The source row was deleted meanwhile.
            return false;
        }
    }

    // Holds the source row until the end of the transaction, so that it cannot be deleted. A delete locks the
    // source row before it cascades to the state table; taking the locks in the same order avoids a deadlock.
    private async Task<bool> LockSourceAsync(object key, CancellationToken cancellationToken)
    {
        var command = CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            var column = _source.Column(SourceKeyName);
            command.CommandText =
                $"SELECT 1 FROM {_source.Name} WHERE {column} = {Add(command, _source, SourceKeyName, key)} FOR KEY SHARE";

            return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
        }
    }

    // First, because it also locks the state row, so that two writers of one row take turns.
    private async Task SaveStateAsync(object key, string hash, string model, CancellationToken cancellationToken)
    {
        var command = CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            (string Property, object? Value)[] values =
            [
                (RagColumnNames.SourceKey, key),
                (RagColumnNames.Status, (int)RagIndexStatus.Done),
                (RagColumnNames.ContentHash, hash),
                (RagColumnNames.Model, model),
                (RagColumnNames.Attempts, 0),
                (RagColumnNames.NextAttemptAt, null),
                (RagColumnNames.LastError, null),
                (RagColumnNames.ClaimedUntil, null),
                (RagColumnNames.UpdatedAt, DateTimeOffset.UtcNow),
            ];
            var columns = values.Select(value => _state.Column(value.Property)).ToList();
            var parameters = values.Select(value => Add(command, _state, value.Property, value.Value)).ToList();
            var updates = columns.Skip(1).Select(column => $"{column} = excluded.{column}");

            command.CommandText =
                $"INSERT INTO {_state.Name} ({string.Join(", ", columns)}) VALUES ({string.Join(", ", parameters)}) "
                + $"ON CONFLICT ({columns[0]}) DO UPDATE SET {string.Join(", ", updates)}";

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // Removes the chunks of every model, not only the current one.
    private async Task ReplaceChunksAsync(
        object key,
        string model,
        IReadOnlyList<(string Text, ReadOnlyMemory<float> Vector)> chunks,
        CancellationToken cancellationToken)
    {
        var delete = CreateCommand();
        await using (delete.ConfigureAwait(false))
        {
            delete.CommandText =
                $"DELETE FROM {_chunks.Name} WHERE {_chunks.Column(RagColumnNames.SourceKey)} = {Add(delete, _chunks, RagColumnNames.SourceKey, key)}";
            await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var half = _chunks.Property(RagColumnNames.Embedding).ClrType == typeof(HalfVector);
        for (var position = 0; position < chunks.Count; position++)
        {
            var (text, vector) = chunks[position];
            object embedding = half
                ? new HalfVector(Array.ConvertAll(vector.ToArray(), value => (Half)value))
                : new Vector(vector);
            (string Property, object Value)[] values =
            [
                (RagColumnNames.SourceKey, key),
                (RagColumnNames.Model, model),
                (RagColumnNames.Position, position),
                (RagColumnNames.Text, text),
                (RagColumnNames.Embedding, embedding),
            ];

            var insert = CreateCommand();
            await using (insert.ConfigureAwait(false))
            {
                var columns = values.Select(value => _chunks.Column(value.Property));
                var parameters = values.Select(value => Add(insert, _chunks, value.Property, value.Value)).ToList();
                insert.CommandText =
                    $"INSERT INTO {_chunks.Name} ({string.Join(", ", columns)}) VALUES ({string.Join(", ", parameters)})";
                await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private DbCommand CreateCommand()
    {
        var command = _context.Database.GetDbConnection().CreateCommand();
        command.Transaction = _context.Database.CurrentTransaction!.GetDbTransaction();
        if (_context.Database.GetCommandTimeout() is { } timeout)
        {
            command.CommandTimeout = timeout;
        }

        return command;
    }

    // Adds a parameter and returns its placeholder in the SQL.
    private static string Add(DbCommand command, Table table, string property, object? value)
    {
        var name = $"@p{command.Parameters.Count}";
        var mapping = table.Property(property).GetRelationalTypeMapping();
        command.Parameters.Add(mapping.CreateParameter(command, name, value, nullable: value is null));

        return name;
    }

    // The quoted names of one entity type's table and columns, which the application may have renamed.
    private sealed class Table(ISqlGenerationHelper sql, IEntityType entityType)
    {
        private readonly StoreObjectIdentifier _table =
            StoreObjectIdentifier.Table(entityType.GetTableName()!, entityType.GetSchema());

        public string Name { get; } = sql.DelimitIdentifier(entityType.GetTableName()!, entityType.GetSchema());

        public IProperty Property(string name) => entityType.FindProperty(name)!;

        public string Column(string property) => sql.DelimitIdentifier(Property(property).GetColumnName(_table)!);
    }
}