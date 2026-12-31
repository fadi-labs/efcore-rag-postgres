namespace EFCore.Rag.Postgres.Internal.Indexing;

// The numbers of the state table's Status column (ADR 0002). They are stored, so they cannot change.
internal enum RagIndexStatus
{
    Waiting = 0,
    Processing = 1,
    Done = 2,
    Failed = 3,
}