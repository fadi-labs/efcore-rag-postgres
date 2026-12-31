using EFCore.Rag.Postgres.Internal.Setup;

using Microsoft.Extensions.AI;

namespace EFCore.Rag.Postgres.Internal.Embedding;

// Calls the application's generator for documents.
internal sealed class RagEmbedder(RagRegistration registration)
{
    public IEmbeddingGenerator<string, Embedding<float>> Generator
        => registration.Generator
            ?? throw new InvalidOperationException(
                "No embedding generator is configured. Call AddEFCoreRag<TContext>().UseEmbeddingGenerator(generator).");

    // Stored with each chunk, so that vectors of different models are never mixed up.
    public string ModelName
    {
        get
        {
            var name = registration.DocumentOptions?.ModelId;
            if (string.IsNullOrWhiteSpace(name))
            {
                name = Generator.GetService<EmbeddingGeneratorMetadata>()?.DefaultModelId;
            }

            return string.IsNullOrWhiteSpace(name)
                ? throw new InvalidOperationException(
                    "The name of the embedding model is unknown, because the generator does not report one. Set it with "
                    + "UseEmbeddingGenerator(generator, o => o.DocumentOptions(new() { ModelId = \"...\" })).")
                : name;
        }
    }

    public async Task<IReadOnlyList<ReadOnlyMemory<float>>> EmbedDocumentsAsync(
        IReadOnlyList<string> texts,
        CancellationToken cancellationToken)
    {
        var embeddings = await Generator
            .GenerateAsync(texts, registration.DocumentOptions?.Clone(), cancellationToken)
            .ConfigureAwait(false);

        return embeddings.Count == texts.Count
            ? [.. embeddings.Select(embedding => embedding.Vector)]
            : throw new InvalidOperationException(
                $"The embedding generator returned {embeddings.Count} vectors for {texts.Count} texts.");
    }
}