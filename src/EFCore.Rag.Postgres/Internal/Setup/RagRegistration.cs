using Microsoft.Extensions.AI;

namespace EFCore.Rag.Postgres.Internal.Setup;

// What AddEFCoreRag and UseEmbeddingGenerator configured.
internal sealed class RagRegistration(Type contextType)
{
    public Type ContextType { get; } = contextType;

    public IEmbeddingGenerator<string, Embedding<float>>? Generator { get; set; }

    public EmbeddingGenerationOptions? DocumentOptions { get; set; }

    public EmbeddingGenerationOptions? QueryOptions { get; set; }
}