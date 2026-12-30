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
}