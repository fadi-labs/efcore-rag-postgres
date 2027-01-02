namespace EFCore.Rag.Postgres;

/// <summary>
/// One chunk found by a search.
/// </summary>
public sealed class RagSearchHit
{
    /// <summary>
    /// Creates a hit.
    /// </summary>
    /// <param name="text">The text of the chunk.</param>
    /// <param name="sourceKey">The primary key of the source row.</param>
    /// <param name="score">The cosine similarity to the question.</param>
    /// <param name="entityName">The name of the source entity type.</param>
    /// <param name="column">The property that was indexed.</param>
    /// <param name="position">The place of the chunk in the text of its row, from 0.</param>
    public RagSearchHit(string text, object sourceKey, double score, string entityName, string column, int position)
    {
        Text = text;
        SourceKey = sourceKey;
        Score = score;
        EntityName = entityName;
        Column = column;
        Position = position;
    }

    /// <summary>The text of the chunk, as it was when the row was indexed.</summary>
    public string Text { get; }

    /// <summary>The primary key of the source row, of the type of the key property.</summary>
    public object SourceKey { get; }

    /// <summary>
    /// The cosine similarity to the question, 1 minus the cosine distance, from -1 to 1. Higher is better.
    /// </summary>
    public double Score { get; }

    /// <summary>The name of the source entity type, for citations.</summary>
    public string EntityName { get; }

    /// <summary>The name of the property given to <c>HasRag</c>, for citations.</summary>
    public string Column { get; }

    /// <summary>The place of the chunk in the text of its row, from 0.</summary>
    public int Position { get; }
}