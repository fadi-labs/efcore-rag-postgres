using System.Linq.Expressions;
using System.Transactions;

using EFCore.Rag.Postgres.Internal.Model;
using EFCore.Rag.Postgres.Internal.Setup;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Storage;

using Pgvector;
using Pgvector.EntityFrameworkCore;

namespace EFCore.Rag.Postgres.Internal.Search;

internal abstract class RagEntitySearch<TEntity>
    where TEntity : class
{
    // Returns the closest chunks, best first.
    public abstract Task<List<RagSearchHit>> RunAsync(
        ReadOnlyMemory<float> vector,
        string modelName,
        int count,
        Expression<Func<TEntity, bool>>? filter,
        CancellationToken cancellationToken);
}

// Searches one chunk table, joined to the set of its source entity, so that its query filters apply.
internal sealed class RagEntitySearch<TEntity, TKey>(DbContext context, IEntityType source) : RagEntitySearch<TEntity>
    where TEntity : class
    where TKey : notnull
{
    // pgvector 0.8 does not scan iteratively by default, and then a filtered search can return too few rows.
    private const string IterativeScan = "SET LOCAL hnsw.iterative_scan = strict_order";

    public override async Task<List<RagSearchHit>> RunAsync(
        ReadOnlyMemory<float> vector,
        string modelName,
        int count,
        Expression<Func<TEntity, bool>>? filter,
        CancellationToken cancellationToken)
    {
        var chunk = context.Model.FindEntityType(RagModelBuilder.ChunkName(source))!;
        var query = chunk.FindProperty(RagColumnNames.Embedding)!.ClrType == typeof(HalfVector)
            ? Query(
                new HalfVector(Array.ConvertAll(vector.ToArray(), value => (Half)value)), modelName, count, filter)
            : Query(new Vector(vector), modelName, count, filter);

        // Compiled here, so a filter that is rejected or cannot be read stops the search before its SQL.
        var compiled = Compile(RagSearchGuard.Mark(query), filter is not null, cancellationToken);
        var rows = await ReadAsync(compiled, cancellationToken).ConfigureAwait(false);

        var entityName = source.ShortName();
        var column = RagEntitySettings.Read(source).Column;
        return [.. rows.Select(row => new RagSearchHit(
            row.Text, row.Key, 1 - row.Distance, entityName, column, row.Position))];
    }

    private IQueryable<Row> Query<TVector>(
        TVector vector,
        string modelName,
        int count,
        Expression<Func<TEntity, bool>>? filter)
        where TVector : class
    {
        var keyName = source.FindPrimaryKey()!.Properties[0].Name;
        IQueryable<TEntity> rows = source.HasSharedClrType ? context.Set<TEntity>(source.Name) : context.Set<TEntity>();
        if (filter is not null)
        {
            rows = rows.Where(filter);
        }

        return context.Set<Dictionary<string, object>>(RagModelBuilder.ChunkName(source))
            .Join(
                rows,
                chunk => EF.Property<TKey>(chunk, RagColumnNames.SourceKey),
                row => EF.Property<TKey>(row, keyName),
                (chunk, row) => new { chunk, row })
            .Where(pair => EF.Property<string>(pair.chunk, RagColumnNames.Model) == modelName)
            .Select(pair => new Row
            {
                Key = EF.Property<TKey>(pair.row, keyName),
                Text = EF.Property<string>(pair.chunk, RagColumnNames.Text),
                Position = EF.Property<int>(pair.chunk, RagColumnNames.Position),
                Distance = EF.Property<TVector>(pair.chunk, RagColumnNames.Embedding).CosineDistance(vector),
            })
            // Only the distance, ascending: another order would keep PostgreSQL from using the HNSW index.
            .OrderBy(row => row.Distance)
            .Take(count);
    }

    // EF Core runs what the filter captures, checks the query through RagSearchGuard and builds the SQL, without
    // running it. The result runs it each time it is read, which a retry needs.
    private static IAsyncEnumerable<Row> Compile(
        IQueryable<Row> query,
        bool filtered,
        CancellationToken cancellationToken)
    {
        try
        {
            return ((IAsyncQueryProvider)query.Provider)
                .ExecuteAsync<IAsyncEnumerable<Row>>(query.Expression, cancellationToken);
        }
        // EF Core's own errors about what it cannot translate are left as they are.
        catch (Exception exception) when (filtered
            && (exception is not (InvalidOperationException or OperationCanceledException)
                || IsAboutAValue(exception.Message)))
        {
            throw new InvalidOperationException(
                "A value in the search filter could not be read. See the inner exception.", exception);
        }
    }

    // EF Core's error about a value that threw when it was read. With sensitive data logging the message names the
    // expression, so only the text around that name is compared.
    private static bool IsAboutAValue(string message)
    {
        if (message == CoreStrings.ExpressionParameterizationException)
        {
            return true;
        }

        var around = CoreStrings.ExpressionParameterizationExceptionSensitive("\0").Split('\0');
        return message.StartsWith(around[0], StringComparison.Ordinal)
            && message.EndsWith(around[1], StringComparison.Ordinal);
    }

    // SET LOCAL lasts until the end of a transaction, so the query runs in one.
    private async Task<List<Row>> ReadAsync(IAsyncEnumerable<Row> query, CancellationToken cancellationToken)
    {
        if (context.Database.CurrentTransaction is not null)
        {
            return await ReadInCallerTransactionAsync(query, cancellationToken).ConfigureAwait(false);
        }

        if (System.Transactions.Transaction.Current is null
            && context.GetService<IDbContextTransactionManager>()
                is not ITransactionEnlistmentManager { EnlistedTransaction: not null })
        {
            return await ReadInOwnTransactionAsync(query, cancellationToken).ConfigureAwait(false);
        }

        // The connection need not have joined that transaction, for example with Enlist=false. It is opened without
        // the execution strategy, which rejects an ambient transaction also when the connection is not part of it.
        var connection = context.GetService<IRelationalConnection>();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (await IsInTransactionAsync(cancellationToken).ConfigureAwait(false))
            {
                return await ReadInCallerTransactionAsync(query, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            await connection.CloseAsync().ConfigureAwait(false);
        }

        // Hides the ambient transaction, because EF Core does not start a transaction of its own inside one.
        using var suppressed = new TransactionScope(
            TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
        var rows = await ReadInOwnTransactionAsync(query, cancellationToken).ConfigureAwait(false);
        suppressed.Complete();
        return rows;
    }

    // Asks the server: a local setting outlasts its statement only in a transaction.
    private async Task<bool> IsInTransactionAsync(CancellationToken cancellationToken)
    {
        var command = context.Database.GetDbConnection().CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            if (context.Database.GetCommandTimeout() is { } timeout)
            {
                command.CommandTimeout = timeout;
            }

            command.CommandText = "SELECT set_config('efcore_rag.in_transaction', 'yes', true)";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            command.CommandText = "SELECT current_setting('efcore_rag.in_transaction', true)";
            return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is "yes";
        }
    }

    private Task<List<Row>> ReadInOwnTransactionAsync(IAsyncEnumerable<Row> query, CancellationToken cancellationToken)
    {
        var database = context.Database;

        // The strategy repeats the whole transaction, as EnableRetryOnFailure requires.
        return database.CreateExecutionStrategy()
            .ExecuteAsync(
                async token =>
                {
                    var transaction = await database.BeginTransactionAsync(token).ConfigureAwait(false);
                    await using (transaction.ConfigureAwait(false))
                    {
                        await database.ExecuteSqlRawAsync(IterativeScan, token).ConfigureAwait(false);
                        var rows = await query.ToListAsync(token).ConfigureAwait(false);
                        await transaction.CommitAsync(token).ConfigureAwait(false);
                        return rows;
                    }
                },
                cancellationToken);
    }

    // The setting would last until the caller's transaction ends, so the old value is put back.
    private async Task<List<Row>> ReadInCallerTransactionAsync(
        IAsyncEnumerable<Row> query,
        CancellationToken cancellationToken)
    {
        var database = context.Database;
        // Keeps one connection for all commands, also with a TransactionScope.
        await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // The vector literal loads pgvector, which defines the setting, before the setting is read.
            var previous = (await database
                .SqlQueryRaw<string>(
                    "SELECT current_setting('hnsw.iterative_scan') AS \"Value\" FROM (SELECT '[1]'::vector) AS loaded")
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false))[0];
            await database.ExecuteSqlRawAsync(IterativeScan, cancellationToken).ConfigureAwait(false);

            List<Row> rows;
            try
            {
                rows = await query.ToListAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                try
                {
                    await RestoreAsync(previous).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // A failed statement aborts the transaction, and its rollback undoes the setting.
                }

                throw;
            }

            await RestoreAsync(previous).ConfigureAwait(false);
            return rows;
        }
        finally
        {
            await database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    // Not cancelled, so that a cancelled search does not leave the setting behind.
    private Task<int> RestoreAsync(string previous)
        => context.Database.ExecuteSqlAsync(
            $"SELECT set_config('hnsw.iterative_scan', {previous}, true)", CancellationToken.None);

    private sealed class Row
    {
        public required TKey Key { get; init; }

        public required string Text { get; init; }

        public required int Position { get; init; }

        public required double Distance { get; init; }
    }
}