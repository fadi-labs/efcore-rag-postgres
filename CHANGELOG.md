# Changelog

Notable changes to the published packages. Versions follow [semantic versioning](https://semver.org) and stay in preview until the API settles.

## Unreleased

### Added

- `IRagRetriever` searches the indexed rows and returns chunks with their source key, cosine similarity and citation details. It joins to the source entity, so query filters apply, and takes a count, a minimum score and a LINQ filter on the source entity. A search whose compiled query ignores query filters is rejected. A subquery of the filter that EF Core runs separately is not checked: it cannot add rows to the hits, but it can reveal whether other rows exist. After a model change, results are incomplete until re-indexing has finished.
- `QueryOptions` sets the options of the embedding call for a question.
- `HasRag` marks a string column for RAG, and a normal migration creates the chunk table, the index state table, the pgvector extension and the indexes.
- `AddEFCoreRag` and `UseEmbeddingGenerator` set up indexing with any `IEmbeddingGenerator`, and `IRagIndexer` chunks and embeds the registered tables on demand. It covers the rows of all tenants and soft-deleted rows, whose text is sent to the embedding provider.
- `ChunkSize` and `ChunkOverlap` set how long text is split, in tokens. Counts are approximate for models that are not from OpenAI.
- A host fails to start if the embedding model's vector size differs from the configured dimensions. Startup waits 10 seconds for the provider. All registered entities of a context need the same dimensions for now.
- Rows are embedded again when their text, chunk settings, dimensions or model changes. Changes to other document options are not detected.
- `UseRag` adds vector support. A migration fails with a clear error if pgvector is older than 0.8.
- `HasRag` fails with a clear error without `UseRag`, and for an entity the database cannot have a foreign key to: a view, a SQL query, no table, or a TPC type with derived types. `UseInternalServiceProvider` is not supported.
