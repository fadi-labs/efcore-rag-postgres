namespace EFCore.Rag.Postgres.Internal;

// The annotations are written into migration snapshots, so renaming one changes users' migrations.
internal static class RagAnnotationNames
{
    // On a source entity type: the name of its RAG column.
    public const string Column = "Rag:Column";

    // On a chunk entity type: marks the table that needs the pgvector version check.
    public const string ChunkTable = "Rag:ChunkTable";
}