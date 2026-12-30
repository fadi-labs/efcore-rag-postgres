namespace EFCore.Rag.Postgres;

/// <summary>
/// Chunks and embeds the rows of registered columns.
/// </summary>
/// <remarks>
/// A call reads every row, ignoring query filters, so it covers all tenants and soft-deleted rows. Rows whose text,
/// chunk settings, dimensions and model have not changed are not embedded again. An error from the embedding provider
/// stops the call; rows saved before it stay, and the next call continues with the rest.
/// </remarks>
public interface IRagIndexer
{
    /// <summary>
    /// Indexes the rows of one registered entity type.
    /// </summary>
    /// <typeparam name="TEntity">An entity type registered with <c>HasRag</c>.</typeparam>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>How many rows were indexed, unchanged and skipped.</returns>
    /// <exception cref="InvalidOperationException">
    /// The entity type is not registered, no generator or model name is configured, or the vector size is wrong.
    /// </exception>
    Task<RagIndexResult> IndexAsync<TEntity>(CancellationToken cancellationToken = default)
        where TEntity : class;

    /// <summary>
    /// Indexes the rows of every registered entity type.
    /// </summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>How many rows were indexed, unchanged and skipped.</returns>
    /// <exception cref="InvalidOperationException">
    /// No generator or model name is configured, or the vector size is wrong.
    /// </exception>
    Task<RagIndexResult> IndexAsync(CancellationToken cancellationToken = default);
}