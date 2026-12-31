using Microsoft.EntityFrameworkCore.Metadata;

namespace EFCore.Rag.Postgres.Internal.Model;

// What HasRag stored in the annotations of a source entity type. They are only read here.
internal sealed record RagEntitySettings(string Column, int Dimensions, int ChunkSize, int ChunkOverlap)
{
    public static IEnumerable<IEntityType> RegisteredTypes(IModel model)
        => model.GetEntityTypes().Where(entityType => FindColumn(entityType) is not null);

    // Null if the entity type is not registered.
    public static string? FindColumn(IReadOnlyEntityType source)
        => (string?)source.FindAnnotation(RagAnnotationNames.Column)?.Value;

    // Only for a registered entity type.
    public static RagEntitySettings Read(IReadOnlyEntityType source)
        => new(
            FindColumn(source)!,
            (int)source[RagAnnotationNames.Dimensions]!,
            (int)source[RagAnnotationNames.ChunkSize]!,
            (int)source[RagAnnotationNames.ChunkOverlap]!);
}