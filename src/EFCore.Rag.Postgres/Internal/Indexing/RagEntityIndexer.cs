using EFCore.Rag.Postgres.Internal.Chunking;
using EFCore.Rag.Postgres.Internal.Embedding;
using EFCore.Rag.Postgres.Internal.Model;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;

namespace EFCore.Rag.Postgres.Internal.Indexing;

internal abstract class RagEntityIndexer
{
    public abstract Task<RagIndexResult> RunAsync(CancellationToken cancellationToken);
}

// Indexes one source table. It reads the rows in pages in key order, so that neither the whole table is held
// in memory nor a reader is open while the generator runs.
internal sealed class RagEntityIndexer<TEntity, TKey>(
    DbContext context,
    IEntityType source,
    RagEmbedder embedder,
    string modelName) : RagEntityIndexer
    where TEntity : class
    where TKey : notnull
{
    private const int PageSize = 100;
    private const int BatchSize = 64;

    private readonly RagEntitySettings _settings = RagEntitySettings.Read(source);
    private readonly string _keyName = source.FindPrimaryKey()!.Properties[0].Name;
    private readonly RagIndexStore _store = new(context, source);

    // How EF compares this key, for example byte arrays by their content.
    private readonly IEqualityComparer<TKey> _keyComparer =
        (ValueComparer<TKey>)source.FindPrimaryKey()!.Properties[0].GetKeyValueComparer();

    private int _indexed;
    private int _unchanged;
    private int _skipped;

    // Every row: indexing covers all tenants and soft-deleted rows.
    private IQueryable<TEntity> Rows
        => (source.HasSharedClrType ? context.Set<TEntity>(source.Name) : context.Set<TEntity>())
            .IgnoreQueryFilters()
            .AsNoTracking();

    public override async Task<RagIndexResult> RunAsync(CancellationToken cancellationToken)
    {
        var chunker = new TextChunker(_settings.ChunkSize, _settings.ChunkOverlap);
        var page = await ReadPageAsync(Rows, cancellationToken).ConfigureAwait(false);

        while (page.Count > 0)
        {
            var current = await ReadStatesAsync(page, cancellationToken).ConfigureAwait(false);
            var pending = new List<PendingRow>();
            var pendingChunks = 0;

            foreach (var row in page)
            {
                var hash = ContentHash.Compute(
                    row.Text,
                    _settings.ChunkSize,
                    _settings.ChunkOverlap,
                    TextChunker.TokenizerName,
                    _settings.Dimensions);
                if (current.TryGetValue(row.Key, out var stored) && stored == hash)
                {
                    _unchanged++;
                    continue;
                }

                var chunks = chunker.Split(row.Text, cancellationToken);
                pending.Add(new PendingRow(row.Key, row.Text, hash, chunks));
                pendingChunks += chunks.Count;
                if (pendingChunks >= BatchSize)
                {
                    await IndexRowsAsync(pending, cancellationToken).ConfigureAwait(false);
                    pending.Clear();
                    pendingChunks = 0;
                }
            }

            await IndexRowsAsync(pending, cancellationToken).ConfigureAwait(false);

            if (page.Count < PageSize)
            {
                break;
            }

            var last = page[^1].Key;
            page = await ReadPageAsync(
                    Rows.Where(entity => EF.Functions.GreaterThan(
                        ValueTuple.Create(EF.Property<TKey>(entity, _keyName)),
                        ValueTuple.Create(last))),
                    cancellationToken)
                .ConfigureAwait(false);
        }

        return new RagIndexResult(_indexed, _unchanged, _skipped);
    }

    private async Task<List<Row>> ReadPageAsync(IQueryable<TEntity> rows, CancellationToken cancellationToken)
        => await rows
            .OrderBy(entity => EF.Property<TKey>(entity, _keyName))
            .Take(PageSize)
            .Select(entity => new Row(EF.Property<TKey>(entity, _keyName), EF.Property<string>(entity, _settings.Column)))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

    // The stored content hash of each row that is indexed with the current model.
    private async Task<Dictionary<TKey, string?>> ReadStatesAsync(List<Row> page, CancellationToken cancellationToken)
    {
        var keys = page.Select(row => row.Key).ToList();
        var done = (int)RagIndexStatus.Done;

        return await context.Set<Dictionary<string, object>>(RagModelBuilder.StateName(source))
            .AsNoTracking()
            .Where(state => keys.Contains(EF.Property<TKey>(state, RagColumnNames.SourceKey))
                && EF.Property<int>(state, RagColumnNames.Status) == done
                && EF.Property<string>(state, RagColumnNames.Model) == modelName)
            .Select(state => new
            {
                Key = EF.Property<TKey>(state, RagColumnNames.SourceKey),
                Hash = EF.Property<string?>(state, RagColumnNames.ContentHash),
            })
            .ToDictionaryAsync(state => state.Key, state => state.Hash, _keyComparer, cancellationToken)
            .ConfigureAwait(false);
    }

    // Embeds outside any transaction, then saves row by row.
    private async Task IndexRowsAsync(List<PendingRow> rows, CancellationToken cancellationToken)
    {
        var texts = rows.SelectMany(row => row.Chunks).ToList();
        var vectors = new List<ReadOnlyMemory<float>>(texts.Count);
        foreach (var batch in texts.Chunk(BatchSize))
        {
            var embedded = await embedder.EmbedDocumentsAsync(batch, cancellationToken).ConfigureAwait(false);
            foreach (var vector in embedded)
            {
                if (vector.Length != _settings.Dimensions)
                {
                    throw new InvalidOperationException(
                        $"The embedding model returned a vector with {vector.Length} dimensions, but RAG on entity "
                        + $"'{source.ShortName()}' is configured with Dimensions({_settings.Dimensions}).");
                }

                vectors.Add(vector);
            }
        }

        var next = 0;
        foreach (var row in rows)
        {
            var chunks = row.Chunks.Select(text => (text, vectors[next++])).ToList();
            if (await _store.SaveAsync(row.Key, row.Hash, modelName, chunks, t => IsUnchangedAsync(row, t), cancellationToken)
                .ConfigureAwait(false))
            {
                _indexed++;
            }
            else
            {
                _skipped++;
            }
        }
    }

    private async Task<bool> IsUnchangedAsync(PendingRow row, CancellationToken cancellationToken)
    {
        var keys = new List<TKey> { row.Key };
        var now = await ReadPageAsync(
                Rows.Where(entity => keys.Contains(EF.Property<TKey>(entity, _keyName))), cancellationToken)
            .ConfigureAwait(false);

        return now.Count == 1 && string.Equals(now[0].Text, row.Text, StringComparison.Ordinal);
    }

    private sealed record Row(TKey Key, string? Text);

    private sealed record PendingRow(TKey Key, string? Text, string Hash, IReadOnlyList<string> Chunks);
}