using EFCore.Rag.Postgres.Internal.Setup;

using Microsoft.Extensions.AI;

namespace EFCore.Rag.Postgres;

/// <summary>
/// Configures the RAG services added by <c>AddEFCoreRag</c>.
/// </summary>
public sealed class RagBuilder
{
    private readonly RagRegistration _registration;

    internal RagBuilder(RagRegistration registration) => _registration = registration;

    /// <summary>
    /// Sets the generator that embeds text. The text of every registered column is sent to its provider,
    /// for all rows: query filters such as tenant or soft delete filters do not apply to indexing.
    /// </summary>
    /// <param name="embeddingGenerator">The generator. It is not disposed by this library.</param>
    /// <param name="configure">Options for the calls to the generator.</param>
    /// <returns>The same builder, so that calls can be chained.</returns>
    public RagBuilder UseEmbeddingGenerator(
        IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
        Action<RagEmbeddingOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(embeddingGenerator);

        var options = new RagEmbeddingOptions();
        configure?.Invoke(options);
        _registration.Generator = embeddingGenerator;
        _registration.DocumentOptions = options.Document;
        _registration.QueryOptions = options.Query;

        return this;
    }
}