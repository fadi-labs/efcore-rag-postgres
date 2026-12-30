namespace EFCore.Rag.Postgres;

/// <summary>
/// What an indexing call did.
/// </summary>
public sealed class RagIndexResult
{
    /// <summary>
    /// Creates a result.
    /// </summary>
    /// <param name="indexed">Rows whose chunks were replaced.</param>
    /// <param name="unchanged">Rows that were already up to date.</param>
    /// <param name="skipped">Rows that changed or were deleted while the call ran.</param>
    public RagIndexResult(int indexed, int unchanged, int skipped)
    {
        Indexed = indexed;
        Unchanged = unchanged;
        Skipped = skipped;
    }

    /// <summary>Rows whose chunks were replaced. A row with no text has no chunks and counts too.</summary>
    public int Indexed { get; }

    /// <summary>Rows that were already up to date.</summary>
    public int Unchanged { get; }

    /// <summary>Rows that changed or were deleted while the call ran. Nothing was written for them.</summary>
    public int Skipped { get; }
}