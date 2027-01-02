# 0006: Retriever API and score

## Status

Accepted, 2026-12-31.

## Context

An application has to search its indexed rows (RET-1) without leaking rows that its query filters hide (RET-2), narrow a search with its own condition (RET-3), and get enough rows back when the filters are selective (RET-5). Builds on [ADR 0004](0004-indexer-and-tokenizer.md).

## Decision

**API**

```csharp
var hits = await retriever.SearchAsync<Product>(
    "waterproof hiking boots",
    new RagSearchOptions<Product> { Count = 10, MinimumScore = 0.5, Filter = p => p.InStock },
    cancellationToken);
```

- `IRagRetriever` is added by `AddEFCoreRag` as a scoped service. It uses the `DbContext` of the caller's scope, because a new scope could lose the signed-in tenant.
- `RagSearchOptions<TEntity>` has `Count` (default 5, at least 1), `MinimumScore` (default none) and `Filter`.
- `RagSearchHit` has `Text`, `SourceKey`, `Score`, and for citations `EntityName`, `Column` (the property given to `HasRag`) and `Position`. One row can give several hits.
- `QueryOptions` sets the options of the embedding call for a question, next to `DocumentOptions`.

**Score**

- Cosine similarity, 1 minus the cosine distance, from -1 to 1. Higher is better. Hits are returned best first.
- `MinimumScore` is applied to the top `Count` results after they are read. The result is the same as filtering in the query, and a high minimum does not cause a long index scan.

**Filters only narrow**

- The chunk table is joined to the source entity's set, so its query filters always apply. `Filter` is added to that set.
- EF Core applies `IgnoreQueryFilters()` to the whole query, also when it is written inside a condition or comes from a captured query. A search whose query has such a call is rejected, with all filters or with named ones.
- The check reads the query that EF Core compiles, through an `IQueryExpressionInterceptor` that `UseRag` registers. By then EF Core has run and inlined what the filter captures, so the check does not guess what EF Core will do with it. The search query carries a marker that only this interceptor removes, so a query that was not checked does not run, and a query from EF Core's cache has passed the check. The application's own queries have no marker and are not affected.
- A direct call in `Filter` is rejected before the question is embedded. Any other is rejected after it, before the search runs its SQL.
- EF Core may run a subquery in `Filter` separately, before the search, for example `Items.Any(spec)` where `spec` is converted implicitly to an expression. The search query then only gets its result, so the subquery is not checked. It cannot add rows to the hits, but it can reveal whether other rows exist.
- Raw SQL in a subquery, for example `FromSqlRaw`, can only decide which of the allowed rows are returned. SQL text built from input is SQL injection, which nothing here prevents.

**What the check does not cover**

- Query filters that the application's own query interceptor removes. The library's interceptor runs before the ones added with `AddInterceptors`, so such a change comes after the check.
- A `Filter` is code of the application and can run anything, for example queries of its own. The check is not a sandbox for filters built from untrusted input.

**One model**

- Only chunks of the current model are searched. Query options without a `ModelId` get the document one. A different `ModelId` is an error.

**Iterative scans**

- A search runs with `hnsw.iterative_scan = strict_order`, set with `SET LOCAL` in a short transaction. In the caller's transaction, the previous value is restored afterwards. With a `TransactionScope` or an enlisted transaction, the server is asked whether the connection is in it. If it is not, for example with `Enlist=false`, the search runs in its own transaction.

## Consequences

- A search fails if `UseRag` is not in effect, for example with `UseInternalServiceProvider`.
- After a model change, results are incomplete until re-indexing has finished.
- pgvector stops an iterative scan after 20,000 tuples by default, or when it has used `work_mem` times `hnsw.scan_mem_multiplier` of memory, so an extremely selective filter can return fewer rows than `Count`. There is no setting for this yet.
- The index is approximate, so a search can miss a row that an exact scan would find.
- A search opens a transaction if the caller has none.
- With a `TransactionScope` or an enlisted transaction, a search makes two more round trips, and opening the connection for them is not retried.
