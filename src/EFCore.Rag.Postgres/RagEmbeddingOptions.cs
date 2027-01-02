using Microsoft.Extensions.AI;

namespace EFCore.Rag.Postgres;

/// <summary>
/// Options for the calls to the embedding generator.
/// </summary>
public sealed class RagEmbeddingOptions
{
    internal RagEmbeddingOptions()
    {
    }

    internal EmbeddingGenerationOptions? Document { get; private set; }

    internal EmbeddingGenerationOptions? Query { get; private set; }

    /// <summary>
    /// Sets the options passed to the generator when it embeds documents. Its <c>ModelId</c>, if set, is stored
    /// with each chunk in place of the generator's default model. Changing the model re-indexes the rows; changing
    /// other options does not.
    /// </summary>
    /// <param name="options">The options. Each call to the generator gets a copy.</param>
    /// <returns>The same builder, so that calls can be chained.</returns>
    public RagEmbeddingOptions DocumentOptions(EmbeddingGenerationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Document = options;
        return this;
    }

    /// <summary>
    /// Sets the options passed to the generator when it embeds the question of a search, for example an input type.
    /// Without a <c>ModelId</c>, the question uses the one of <see cref="DocumentOptions"/>. A search fails if the
    /// <c>ModelId</c> differs from the model of the documents, because their vectors cannot be compared.
    /// </summary>
    /// <param name="options">The options. Each call to the generator gets a copy.</param>
    /// <returns>The same builder, so that calls can be chained.</returns>
    public RagEmbeddingOptions QueryOptions(EmbeddingGenerationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Query = options;
        return this;
    }
}