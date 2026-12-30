# efcore-rag-postgres

Open source .NET library that adds retrieval (RAG) to an existing Entity Framework Core and PostgreSQL application.

Early development: nothing is published yet. See the [requirements](docs/requirements.md).

## Registration and migration

So far the library creates the storage and indexes it on demand. It does not search yet. It needs .NET 10 or 11, and PostgreSQL with pgvector 0.8 or later.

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
