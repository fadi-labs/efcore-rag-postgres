# efcore-rag-postgres

Open source .NET library that adds retrieval (RAG) to an existing Entity Framework Core and PostgreSQL application.

Early development: nothing is published yet. See the [requirements](docs/requirements.md).

## Registration and migration

So far the library creates the storage. It does not embed or search yet. It needs .NET 10 or 11, and PostgreSQL with pgvector 0.8 or later.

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
