namespace EFCore.Rag.Postgres;

/// <summary>
/// Settings for one RAG column, set in the <c>HasRag</c> call.
/// </summary>
public sealed class RagOptionsBuilder
{
    internal RagOptionsBuilder()
    {
    }

    internal int? VectorDimensions { get; private set; }

    internal string Language { get; private set; } = "english";

    internal int ChunkTokens { get; private set; } = 512;

    internal int OverlapTokens { get; private set; } = 64;

    /// <summary>
    /// Sets the number of dimensions the embedding model returns. Required, from 1 to 4,000.
    /// All registered entities of a context need the same dimensions, because they share one embedding
    /// generator. A migration accepts different sizes, but startup and indexing fail.
    /// </summary>
    /// <param name="dimensions">The vector size.</param>
    /// <returns>The same builder, so that calls can be chained.</returns>
    public RagOptionsBuilder Dimensions(int dimensions)
    {
        VectorDimensions = dimensions;
        return this;
    }

    /// <summary>
    /// Sets the PostgreSQL text search configuration of the full-text index. Defaults to <c>english</c>.
    /// </summary>
    /// <param name="language">The name of a text search configuration, for example <c>german</c>.</param>
    /// <returns>The same builder, so that calls can be chained.</returns>
    public RagOptionsBuilder TextSearchLanguage(string language)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(language);
        Language = language;
        return this;
    }

    /// <summary>
    /// Sets the largest chunk size in tokens. Defaults to 512, and must be at least 1. Text within this size
    /// stays whole. Tokens are counted with <c>cl100k_base</c>, so counts are approximate for models that are
    /// not from OpenAI. Changing it needs no migration: the next indexing run re-indexes the rows.
    /// </summary>
    /// <param name="tokens">The chunk size.</param>
    /// <returns>The same builder, so that calls can be chained.</returns>
    public RagOptionsBuilder ChunkSize(int tokens)
    {
        ChunkTokens = tokens;
        return this;
    }

    /// <summary>
    /// Sets how many tokens of a chunk are repeated at the start of the next one. Defaults to 64, from 0 to
    /// below the chunk size. The overlap counts towards the chunk size. Changing it needs no migration.
    /// </summary>
    /// <param name="tokens">The overlap.</param>
    /// <returns>The same builder, so that calls can be chained.</returns>
    public RagOptionsBuilder ChunkOverlap(int tokens)
    {
        OverlapTokens = tokens;
        return this;
    }
}