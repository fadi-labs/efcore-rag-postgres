# 0001: Registration API

## Status

Accepted, 2026-12-30.

## Context

A developer marks one text column for RAG, and a normal EF Core migration creates the storage (REG-1, REG-2). EF Core configures the model and the database provider in two separate places, and it cannot map vector columns without a provider plugin.

## Decision

Two public extension methods:

```csharp
// Once per DbContext: vector support and the pgvector version check
options.UseNpgsql(connectionString, o => o.UseRag());

// Once per entity: which column, and its settings
modelBuilder.Entity<Product>()
    .HasRag(p => p.Description, rag => rag.Dimensions(1536).TextSearchLanguage("english"));
```

- `HasRag` adds the chunk and state tables to the model. `Dimensions` is required, from 1 to 4,000. `TextSearchLanguage` defaults to `english`.
- `UseRag` calls `UseVector()` from `Pgvector.EntityFrameworkCore`. It also makes a migration that creates a chunk table fail with a clear error if pgvector is older than 0.8.
- `HasRag` and `UseRag` are in the `Microsoft.EntityFrameworkCore` namespace, as `UseNpgsql` is, so they need no extra `using`. `RagOptionsBuilder` is in `EFCore.Rag.Postgres`.
- An entity has one RAG column. A second one is an error.
- The entity needs a primary key with one column, configured before `HasRag`. A missing or composite key is an error.

## Consequences

- Without `UseRag`, EF Core fails because it cannot map the vector column. It does not create an empty migration.
- `UseRag` is one line more than the setup shown in the requirements. `AddEFCoreRag` (T02) should call it, so that most applications do not have to.
- Tables with a composite key, such as `TenantId` plus `Id`, cannot be registered yet. A table with the key `Id` and an ordinary `TenantId` column can. Composite keys can be added later without changing existing tables.
- The version check replaces the provider's migrations SQL generator, so it can conflict with another extension that replaces the same service.
