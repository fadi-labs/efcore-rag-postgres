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
- The entity's rows must be in a table, so that the database can have the foreign key of [ADR 0002](0002-storage-schema.md). An entity mapped to a view, to a SQL query or to no table is an error. With TPC mapping, a type with derived types is an error, because no single table holds its rows. TPH, TPT and TPC types without derived types work.

## Consequences

- Without `UseRag`, `HasRag` fails while the model is built, with a message that names the call. This also stops `migrations add`, and applies to applications that call `UseVector()` themselves.
- `UseRag` registers services with EF Core, which does not apply them automatically to an internal service provider the application supplies. So `HasRag` also fails with `UseInternalServiceProvider`, and this setup is not supported.
- A standalone `ModelBuilder`, built from `NpgsqlConventionSetBuilder.Build()` without a `DbContext`, is not supported: build the model through a `DbContext` that uses `UseRag`.
- `UseRag` is one line more than the setup shown in the requirements. `AddEFCoreRag` (T02) should call it, so that most applications do not have to.
- Tables with a composite key, such as `TenantId` plus `Id`, cannot be registered yet. A table with the key `Id` and an ordinary `TenantId` column can. Composite keys can be added later without changing existing tables.
- The version check replaces the provider's migrations SQL generator, so it can conflict with another extension that replaces the same service.
