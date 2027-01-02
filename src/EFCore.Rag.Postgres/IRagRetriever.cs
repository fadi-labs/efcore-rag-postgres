namespace EFCore.Rag.Postgres;

/// <summary>
/// Searches the indexed rows of registered columns.
/// </summary>
/// <remarks>
/// A search uses the <c>DbContext</c> of the scope that the retriever comes from, and joins to the source entity, so
/// the query filters of that context apply, for example for tenants and soft delete. It only reads chunks of the
/// current embedding model, so results are incomplete after a model change until re-indexing has finished. Its
/// results are also incomplete while rows are not indexed yet.
/// </remarks>
public interface IRagRetriever
{
    /// <summary>
    /// Returns the chunks closest to a question, best first. The question is sent to the embedding provider.
    /// </summary>
    /// <typeparam name="TEntity">An entity type registered with <c>HasRag</c>.</typeparam>
    /// <param name="query">The question.</param>
    /// <param name="options">The count, minimum score and filter. Without them, at most 5 hits are returned.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The hits. One row can give several.</returns>
    /// <exception cref="ArgumentException">The question is empty.</exception>
    /// <exception cref="InvalidOperationException">
    /// The entity type is not registered, or its class is registered as several shared-type entities; the filter uses
    /// <c>IgnoreQueryFilters</c> or has a value that cannot be read; <c>UseRag</c> is not in effect; no generator or
    /// model name is configured; the query options name another model; or the vector size is wrong.
    /// </exception>
    Task<IReadOnlyList<RagSearchHit>> SearchAsync<TEntity>(
        string query,
        RagSearchOptions<TEntity>? options = null,
        CancellationToken cancellationToken = default)
        where TEntity : class;
}