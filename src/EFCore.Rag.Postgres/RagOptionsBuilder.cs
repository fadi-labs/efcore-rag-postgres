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

    /// <summary>
    /// Sets the number of dimensions the embedding model returns. Required, from 1 to 4,000.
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
}