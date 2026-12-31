namespace EFCore.Rag.Postgres.Internal.Model;

// The annotations are written into migration snapshots, so renaming one changes users' migrations.
internal static class RagAnnotationNames
{
    // On the model while it is being built: UseRag was called. Removed again, so never in a snapshot.
    public const string UseRag = "Rag:UseRag";

    // On a source entity type: the name of its RAG column.
    public const string Column = "Rag:Column";

    // On a source entity type: what indexing needs besides the column. They do not affect migrations.
    public const string Dimensions = "Rag:Dimensions";
    public const string ChunkSize = "Rag:ChunkSize";
    public const string ChunkOverlap = "Rag:ChunkOverlap";

    // On a chunk entity type: marks the table that needs the pgvector version check.
    public const string ChunkTable = "Rag:ChunkTable";
}