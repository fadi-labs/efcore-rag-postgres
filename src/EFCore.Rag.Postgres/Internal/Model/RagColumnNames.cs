namespace EFCore.Rag.Postgres.Internal.Model;

// The properties of the chunk and state tables (ADR 0002). Their columns are in users' migrations,
// so renaming one changes the schema.
internal static class RagColumnNames
{
    // On both tables.
    public const string SourceKey = "SourceKey";
    public const string Model = "Model";

    // On a chunk table.
    public const string Position = "Position";
    public const string Text = "Text";
    public const string Embedding = "Embedding";

    // On a state table.
    public const string Status = "Status";
    public const string ContentHash = "ContentHash";
    public const string Attempts = "Attempts";
    public const string NextAttemptAt = "NextAttemptAt";
    public const string LastError = "LastError";
    public const string ClaimedUntil = "ClaimedUntil";
    public const string UpdatedAt = "UpdatedAt";
}