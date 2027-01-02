using EFCore.Rag.Postgres.Internal.Setup;

using Microsoft.Extensions.AI;

namespace EFCore.Rag.Postgres.Internal.Embedding;

// Calls the application's generator for documents and questions.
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

    public Task<IReadOnlyList<ReadOnlyMemory<float>>> EmbedDocumentsAsync(
        IReadOnlyList<string> texts,
        CancellationToken cancellationToken)
        => EmbedAsync(texts, registration.DocumentOptions?.Clone(), cancellationToken);

    public async Task<ReadOnlyMemory<float>> EmbedQueryAsync(string question, CancellationToken cancellationToken)
        => (await EmbedAsync([question], QueryOptions(), cancellationToken).ConfigureAwait(false))[0];

    // A copy of the query options that names the model of the documents, or null to let the generator choose it.
    private EmbeddingGenerationOptions? QueryOptions()
    {
        var model = ModelName;
        var options = registration.QueryOptions?.Clone();
        if (!string.IsNullOrWhiteSpace(options?.ModelId))
        {
            return options.ModelId == model
                ? options
                : throw new InvalidOperationException(
                    $"QueryOptions names the model '{options.ModelId}', but documents are embedded with '{model}'. "
                    + "Vectors of different models cannot be compared.");
        }

        if (!string.IsNullOrWhiteSpace(registration.DocumentOptions?.ModelId))
        {
            options ??= new EmbeddingGenerationOptions();
            options.ModelId = model;
        }

        return options;
    }

    private async Task<IReadOnlyList<ReadOnlyMemory<float>>> EmbedAsync(
        IReadOnlyList<string> texts,
        EmbeddingGenerationOptions? options,
        CancellationToken cancellationToken)
    {
        var embeddings = await Generator.GenerateAsync(texts, options, cancellationToken).ConfigureAwait(false);

        return embeddings.Count == texts.Count
            ? [.. embeddings.Select(embedding => embedding.Vector)]
            : throw new InvalidOperationException(
                $"The embedding generator returned {embeddings.Count} vectors for {texts.Count} texts.");
    }
}