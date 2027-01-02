# efcore-rag-postgres

Open source .NET library that adds retrieval (RAG) to an existing Entity Framework Core and PostgreSQL application.

Early development: nothing is published yet. See the [requirements](docs/requirements.md).

## Registration and migration

So far the library creates the storage, indexes it on demand and searches it. It needs .NET 10 or 11, and PostgreSQL with pgvector 0.8 or later.

```csharp
// Once per DbContext: vector support and the pgvector version check
options.UseNpgsql(connectionString, o => o.UseRag());

// Once per entity, in OnModelCreating, after the entity's key is configured
modelBuilder.Entity<Product>()
    .HasRag(p => p.Description, rag => rag.Dimensions(1536).TextSearchLanguage("english"));
```

Then run `dotnet ef migrations add AddProductRag`. The migration creates the pgvector extension, a `ProductRagChunks` table and a `ProductRagState` table, in the same database schema as the `Product` table. The columns of the `Product` table do not change.

- `Dimensions` is required, from 1 to 4,000. Above 2,000 the column is `halfvec`.
- `TextSearchLanguage` sets the language of the full-text index. It defaults to `english`.
- An entity has one RAG column and needs a primary key with one column.
- `HasRag` fails without `UseRag`, also when you call `UseVector()` yourself. EF Core does not apply `UseRag` automatically with `UseInternalServiceProvider`, so that setup is not supported.
- The entity's rows must be in a table, so that deleting a row also deletes its chunks. A view, a SQL query or no table is an error. TPH and TPT work. With TPC, only a type without derived types works.

## Indexing

```csharp
services.AddDbContext<ShopDbContext>(options => options.UseNpgsql(connectionString));
services.AddEFCoreRag<ShopDbContext>()
    .UseEmbeddingGenerator(embeddingGenerator);

// In a console application, a job or a request
var result = await serviceProvider.GetRequiredService<IRagIndexer>().IndexAsync(cancellationToken);
```

`embeddingGenerator` is any `IEmbeddingGenerator<string, Embedding<float>>` from [Microsoft.Extensions.AI](https://learn.microsoft.com/dotnet/ai/iembeddinggenerator). `IndexAsync<Product>()` indexes one table. The result counts the rows that were indexed, unchanged and skipped. A row is skipped if it changed or was deleted while it was being embedded; the next call picks it up.

**What is sent to the provider:** the text of every registered column, for every row. Indexing ignores all query filters, so this includes the rows of all tenants and soft-deleted rows. The fixed word `dimensions` is also sent, to check the vector size.

- `AddEFCoreRag` calls `UseRag` for you. It needs the context to be registered with dependency injection, and it supports one context per application. If your `OnConfiguring` calls `UseNpgsql` only when `!optionsBuilder.IsConfigured`, remove that condition. A design-time factory (`IDesignTimeDbContextFactory`) still has to call `UseRag` itself.
- If you pass your own `NpgsqlDataSource` to `UseNpgsql`, call `UseVector()` on its builder too: `dataSourceBuilder.UseVector()`. `UseRag` cannot change a data source that is already built.
- When a host starts, the vector size is checked against `Dimensions`, and a mismatch stops startup. If the provider cannot be reached or does not answer within 10 seconds, a warning is logged and the first indexing call checks instead.
- All registered entities of a context need the same `Dimensions` for now. Different sizes stop startup and indexing, although a migration accepts them.
- Long text is split at paragraphs, then sentences. Set the sizes with `rag.ChunkSize(512).ChunkOverlap(64)`, in tokens; these are the defaults. Tokens are counted with `cl100k_base`, so counts are approximate for models that are not from OpenAI.
- A row is embedded again when its text, the chunk settings, the dimensions or the model changes. **Changes to other document options are not detected**, so clear the state table if such a change should re-index.
- The model name is taken from `DocumentOptions` (`ModelId`), else from the generator.
- An error from the provider stops the call. Rows saved before it stay, and the next call continues. There are no retries yet, and no background worker.

## Search

```csharp
// IRagRetriever is scoped: take it from the same scope as your DbContext, for example the request
var hits = await retriever.SearchAsync<Product>(
    "waterproof hiking boots",
    new RagSearchOptions<Product> { Count = 10, MinimumScore = 0.5, Filter = p => p.InStock },
    cancellationToken);
```

Each hit has the chunk `Text`, the `SourceKey` of its row, a `Score`, and `EntityName`, `Column` and `Position` for citations. One row can give several hits. The options are optional: `Count` defaults to 5, and there is no minimum score or filter.

**An entity without a query filter returns rows of all tenants, and soft-deleted rows.** The library cannot know which column holds the tenant. If your data has tenants or soft delete, define the filter with `HasQueryFilter` on every entity you register.

**Results are incomplete after a model change until re-indexing has finished.** A search only reads chunks of the current model, so rows that are still indexed with the previous model are not found.

- The score is the cosine similarity, from -1 to 1. Higher is better, and the best hit comes first. `MinimumScore` is applied to the top `Count` hits.
- A search joins to your entity on the `DbContext` of the current scope, so your query filters apply, for example for tenants and soft delete.
- `Filter` is added to your query filters. A search whose compiled query has `IgnoreQueryFilters`, for example through a captured query, is rejected. A direct call in the filter is rejected before the question is sent to the provider; any other after that, before the search runs its SQL.
- EF Core may run a subquery in `Filter` separately, for example `Items.Any(spec)` where `spec` is converted implicitly to an expression. Such a query is then not checked. It cannot add rows to the hits, but it can reveal whether other rows exist. The check also does not cover a query interceptor of your own that removes filters, and it is not a sandbox for filters built from untrusted input.
- The question is sent to the embedding provider. Set options for it with `o.QueryOptions(...)` in `UseEmbeddingGenerator`. It uses the model of `DocumentOptions`; another `ModelId` is an error.
- A search sets `hnsw.iterative_scan = strict_order` for its own query, so that a filtered search still returns enough rows. It opens a transaction for this, or uses yours and restores the previous value.
- pgvector limits how far such a scan goes, by default to 20,000 tuples (`hnsw.max_scan_tuples`) and to `work_mem` times `hnsw.scan_mem_multiplier` of memory. An extremely selective filter can therefore return fewer hits than `Count`. The library has no setting for this yet.
