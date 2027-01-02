# Tasks

Work through these in order, one pull request per task. Requirement ids refer to [requirements.md](requirements.md), and the workflow is in [workflow.md](workflow.md).

"Unit" means fake models and no database. "Integration" means real PostgreSQL through Docker. All tests run on .NET 10 with EF Core 10 and on .NET 11 with EF Core 11.

## MVP

- [x] **T01: Registration and migration**

  `HasRag` and a normal migration create the storage.

  - Requirements: REG-1, REG-2, REG-3, REG-5, REG-6, RET-5 (version minimum)
  - Depends on: none
  - Estimated files: 24
  - Acceptance criteria:
    - One `HasRag` call adds a chunk table and a state table, and the source table's columns are unchanged. *Unit: compare the model before and after.*
    - `migrations add` generates code that compiles and creates the pgvector extension, both tables, the HNSW index and the full-text index, with no extra text-search column. *Integration: scaffold, compile, apply, inspect the catalog.*
    - The full-text index language is a `HasRag` option that defaults to `english`. *Unit and integration.*
    - A second `migrations add` with no model change is empty. *Integration.*
    - The migration applies to a database that already has rows, and they are unchanged. *Integration.*
    - Deleting a source row deletes its chunks and state, including through raw SQL. *Integration.*
    - 2,000 dimensions uses `vector`, 2,001 uses `halfvec`, and both get an index. *Unit and integration.*
    - Two entities with different key types can be registered. A second column on one entity gives a clear error. *Unit and integration.*
    - pgvector older than 0.8 gives a clear error. *Integration, on an older image.*
  - Non-goals: embedding, searching, saving pending marks, composite text columns.
  - ADRs: public API and schema (including the state columns T04 needs, to avoid a second migration); supported versions.
  - Plan (approved 2026-12-30):
    - Decisions:
      - `HasRag` chooses a column, once per entity. `UseRag` sets up vector support and the pgvector version check, once per `DbContext`. See [ADR 0001](decisions/0001-registration-api.md).
      - Primary keys with one column only. Composite keys give a clear error for now. See [ADR 0001](decisions/0001-registration-api.md).
      - Each registered entity gets its own chunk table and its own state table. The state table is the to-do list for indexing. See [ADR 0002](decisions/0002-storage-schema.md).
      - .NET 10 and 11 only, with pgvector 0.8 or later. See [ADR 0003](decisions/0003-supported-versions.md).
    - Build steps (ADRs approved 2026-12-30):
      1. Add package references per framework, then `HasRag`. It builds both tables directly in the model, so forgetting `UseRag` fails loudly and does not give an empty migration.
      2. Validate with clear errors: a second column on an entity, a missing or composite key, and dimensions below 1 or above 4,000 (the `halfvec` index limit).
      3. Add `UseRag`. Its SQL generator checks the pgvector version before creating a chunk table. It needs a small `#if`, because the Npgsql base class differs between 10 and 11.
    - Tests, on both frameworks:
      - Unit: source columns unchanged, two tables added, language default and override, 2,000 and 2,001 dimensions both indexed, `int` and `Guid` keys together, and every validation error.
      - Integration on pgvector 1.0.0: scaffold, compile and apply a migration, then inspect the catalog for the extension, tables, indexes, language and absence of a text-search column. A second scaffold is empty. Existing rows are unchanged. EF and raw SQL deletes remove chunks and state.
      - Integration on other images: 0.8.0 works. 0.7.4 fails with the clear error and leaves no RAG tables.
    - Change after the build (2026-12-30): the integration tests use the PostgreSQL servers in `compose.yaml` instead of Testcontainers, so the databases can be opened after a run.
    - Files (34 changed, 27 planned):
      - `src/EFCore.Rag.Postgres` (10): csproj, `PublicAPI.Unshipped.txt`, `RagEntityTypeBuilderExtensions`, `RagOptionsBuilder`, `RagNpgsqlOptionsExtensions`, and in `Internal/`: `RagModelBuilder`, `RagModelConvention`, `RagAnnotationNames`, `RagOptionsExtension`, `RagMigrationsSqlGenerator`
      - Unit tests (4): `HasRagModelTests`, `HasRagValidationTests`, `TestModels`, delete `UnitTest1`
      - Integration tests (8): csproj, `PostgresFixture`, `TestContexts`, `MigrationHarness`, `MigrationTests`, `CascadeDeleteTests`, `PgvectorVersionTests`, delete `UnitTest1`
      - Docs (7): three ADRs, `docs/tasks.md`, `docs/requirements.md`, `README.md`, `CHANGELOG.md`
      - Repository (5): `compose.yaml`, `.github/workflows/ci.yml`, `.gitignore`, `AGENTS.md`, `CONTRIBUTING.md`

- [x] **T02: Index a table on demand**

  One `IRagIndexer` call chunks and embeds a table.

  - Requirements: CHK-1, CHK-2, CHK-4, CHK-5, EMB-1, EMB-3 (documents), EMB-4 (stale marking), REG-4, IDX-6
  - Depends on: T01
  - Estimated files: 28
  - Acceptance criteria:
    - Short text stays whole. Long text splits at paragraphs, then sentences, within the token limit and with overlap. Size and overlap are configurable and default to 512 and 64. *Unit.*
    - `IRagIndexer` runs from a plain console-style host and stores position, text, vector and model for every row, across all tenants. *Integration.*
    - Unchanged rows are not embedded again. Changed text, chunk settings or model causes re-indexing. *Integration: count fake model calls.*
    - Chunks are replaced atomically, and text that changes during embedding is not marked as current. *Integration.*
    - A wrong vector size stops startup with a message naming both sizes. *Unit.*
    - Document options reach the generator. *Unit.*
    - The core references no provider SDK or DataIngestion package. *Unit: check references.*
  - Non-goals: hosted worker, retries, several instances, custom chunkers.
  - ADR: indexer and registration API, tokenizer choice.
  - Plan (approved 2026-12-30):
    - Approved with the plan:
      - **ADR 0004 (new): indexer and registration API, tokenizer.** Contents are under Decisions.
      - **ADR 0002 (amend): state numbers.** It says T04 defines `Status` and nothing writes to the table before then, but T02 must write it. Proposed: 0 waiting, 1 processing, 2 done, 3 failed. T02 writes only 2.
      - **Soft-deleted rows are embedded too.** Indexing across tenants ignores all query filters, so their text also goes to the provider. Search still hides them (T03).
    - Decisions:
      - **Setup:** `services.AddEFCoreRag<ShopDbContext>().UseEmbeddingGenerator(generator, o => o.DocumentOptions(...))`. It also applies `UseRag`, as ADR 0001 suggests. One context per application for now; a second gives a clear error. (EMB-1, EMB-3)
      - **Indexer:** `IndexAsync<TEntity>()` for one table, `IndexAsync()` for all. Both return counts of indexed, unchanged and skipped rows. (IDX-6)
      - **Chunk settings:** `ChunkSize(512)` and `ChunkOverlap(64)` in `HasRag`. Changing them needs no migration. (CHK-1, CHK-2)
      - **Tokenizer:** `Microsoft.ML.Tokenizers` with the offline `cl100k_base` data package. Counts are approximate for non-OpenAI models; a custom tokenizer can come later. (CHK-5)
      - **Model name:** from the document options, else the generator's metadata, else a clear error.
      - **Stale check:** compare the stored model and a SHA-256 of text, chunk settings, tokenizer and dimensions. Nothing is written just to mark a row stale. (CHK-4, EMB-4)
      - **Size check:** embed one fixed word at host startup and compare sizes. Without a host, the first index call checks. If the provider is unreachable, startup logs a warning and continues. (REG-4)
    - Build steps:
      1. Write both ADR changes; add packages, chunk settings and their validation (size at least 1, overlap from 0 to below size).
      2. Build the chunker: paragraphs, then sentences, then tokens. Overlap counts towards the limit.
      3. Add registration, document options and the size check.
      4. Build the indexer: read pages in key order, skip current rows, embed in batches of 64 chunks outside any transaction.
      5. Save each row in one transaction: lock its state row, re-read the text, then replace its chunks. If the text changed, write nothing and count it as skipped. A row deleted meanwhile is also skipped.
      6. Run saves through EF's execution strategy, so `EnableRetryOnFailure` works. Empty text gets no chunks and is marked done.
      7. A provider error stops the call. Finished rows stay, and the next call continues. Retries are T04.
    - **Check first in step 4:** key-order paging for `int`, `Guid` and `string` keys on both EF versions.
    - Tests (.NET 10 and 11):
      - **Unit, chunker:** short text whole, paragraph then sentence splits, token limit, overlap, defaults and custom values.
      - **Unit, setup:** wrong size stops startup and names both sizes; document options reach the generator; no provider SDK or DataIngestion reference.
      - **Integration, indexing:** from a plain `ServiceCollection`, two tenants, checking position, text, vector and model for every row.
      - **Integration, re-indexing:** a second run makes no document embedding calls; changed text, chunk settings or model re-embeds.
      - **Integration, safety:** a failed save keeps the old chunks; text changed during embedding is not marked current; changed chunk settings scaffold an empty migration.
    - Files (about 35, limit 50):
      - **`src/EFCore.Rag.Postgres` (8):** csproj, `PublicAPI.Unshipped.txt`, `RagOptionsBuilder`, `RagServiceCollectionExtensions`, `RagBuilder`, `RagEmbeddingOptions`, `IRagIndexer`, `RagIndexResult`
      - **`src/.../Internal` (10):** `RagModelBuilder`, `RagAnnotationNames`, `TextChunker`, `ContentHash`, `RagEmbedder`, `RagStartupCheck`, `RagIndexer`, `RagEntityIndexer`, `RagIndexStore`, `RagIndexStatus`
      - **Unit tests (6):** csproj, `TextChunkerTests`, `ContentHashTests`, `RagStartupCheckTests`, `RagRegistrationTests`, `HasRagValidationTests`
      - **Integration tests (5):** csproj, `IndexContext`, `IndexerTests`, `IndexerSafetyTests`, `MigrationTests`
      - **Shared by both test projects (1):** `tests/Shared/FakeEmbeddingGenerator.cs`
      - **Docs (5):** ADR 0004, ADR 0002, `docs/tasks.md`, `README.md`, `CHANGELOG.md`
    - **Not included:** hosted worker, retries, several instances, custom chunkers, query options (T03).
    - **Done when:** `dotnet build`, unit tests, integration tests and `dotnet format` all pass.

- [x] **T13: Group the code by feature**

  Contributors can find code by feature, and a test fails when one group depends on another that it should not. Do it before T03, so that search starts in the new layout.

  - Requirements: none. It is a refactoring that keeps T03 to T07 maintainable.
  - Depends on: T02
  - Estimated files: 41, mostly moves. Over the usual 30, but under the limit of 50.
  - Layout: public types stay in the project root. `Internal/` gets these groups, and each namespace matches its folder:

    | Group | Types | May use |
    | --- | --- | --- |
    | `Model` | `RagModelBuilder`, `RagModelConvention`, `RagAnnotationNames`, new `RagColumnNames` and `RagEntitySettings` | none |
    | `Migrations` | `RagMigrationsSqlGenerator` | `Model` |
    | `Setup` | `RagOptionsExtension`, `RagRegistration` | `Model`, `Migrations` |
    | `Chunking` | `TextChunker`, `ContentHash` | none |
    | `Embedding` | `RagEmbedder`, `RagStartupCheck` | `Model`, `Setup` |
    | `Indexing` | `RagIndexer`, `RagEntityIndexer`, `RagIndexStore`, `RagIndexStatus` | `Model`, `Setup`, `Chunking`, `Embedding` |

  - Acceptance criteria:
    - Internal types are in the groups above, and both test projects use the same group names where they apply. *Reviewer check.*
    - A group that uses a group outside its "May use" list fails, including use inside a method body. A new group without a list also fails. *Unit.*
    - `Chunking` does not use EF Core, Npgsql or pgvector. *Unit.*
    - Column property names of the chunk and state tables are defined once and used by the model, the indexer and the store. *Reviewer check.*
    - Entity settings are read from annotations in one place, `RagEntitySettings`. *Unit: the values given to `HasRag` are read back.*
    - The public API files are unchanged, and public types keep their namespaces. *Build, with the API analyzer.*
    - Behavior and schema are unchanged. *All existing unit and integration tests pass on both frameworks, with no assertion changed.*
  - Non-goals: new projects or packages, interfaces with one implementation, custom chunkers, empty folders for later tasks, behavior changes.
  - ADR: a short one for the groups and their dependency rules. No public API or schema change.
  - Plan (approved 2026-12-31):
    - Refactoring only. No requirement ids, no behavior, public API or schema change.
    - Decisions (approved):
      - **ADR 0005 (new):** the six groups, their "May use" lists, and that groups may use the public types in the root. No other ADR is needed.
      - **Dependency test uses Roslyn** (`Microsoft.CodeAnalysis.CSharp`, unit test project only). It reads the source, so it sees method bodies and constants. Tools that read the compiled DLL miss constants such as `RagAnnotationNames.Column`, because the compiler copies their values.
      - **Test files move into group folders but keep their namespaces**, so test names and scaffolded migrations stay the same.
      - **`RegisteredTypes` moves** from `RagStartupCheck` to `RagEntitySettings`, because it also reads an annotation.
    - Steps:
      1. Run all tests first, to have a baseline on .NET 10 and 11.
      2. Write ADR 0005, and add the `Internal/` groups to the layout in `AGENTS.md`.
      3. Move the 14 internal files with `git mv`, then update namespaces and usings. Build and test before changing any code.
      4. Add `RagColumnNames` and use it in the model builder, indexer and store. The names themselves stay the same.
      5. Add `RagEntitySettings` (column, dimensions, chunk size, overlap) and use it wherever these annotations are read. Annotation names stay the same, because they are in users' migration snapshots.
      6. Move the test files, then add the new tests.
      7. Run build, unit tests, integration tests and `dotnet format`.
    - How each criterion is checked:
      - **Groups and folder names:** reviewer check against the task's list.
      - **Forbidden use fails:** unit tests give the checker small samples: use in a method body, use of a constant, and a group without a list. Then it checks the real source.
      - **No false pass:** the test also fails if it finds no source files or cannot resolve a name.
      - **`Chunking` stays independent:** the same test rejects EF Core, Npgsql and pgvector there.
      - **Column names defined once:** reviewer check. Existing tests keep their literal names, so they catch a changed value.
      - **Settings read in one place:** a unit test reads back custom and default `HasRag` values.
      - **Public API:** both `PublicAPI.*.txt` files are unchanged and the build passes.
      - **Behavior and schema:** all existing tests pass with no assertion changed. Only usings and file locations may differ.
    - Files (39, limit 50):
      - **`Internal/` (16):** 14 moved as listed in the task, plus new `Model/RagColumnNames.cs` and `Model/RagEntitySettings.cs`
      - **Public files, usings only (4):** `RagBuilder`, `RagEntityTypeBuilderExtensions`, `RagNpgsqlOptionsExtensions`, `RagServiceCollectionExtensions`
      - **Unit tests moved (6):** `Chunking/` `TextChunkerTests`, `ContentHashTests`; `Model/` `HasRagModelTests`, `HasRagValidationTests`; `Setup/` `RagRegistrationTests`; `Embedding/` `RagStartupCheckTests`
      - **Unit tests new or changed (3):** `Model/RagEntitySettingsTests`, `DependencyRuleTests`, csproj
      - **Integration tests moved (7):** `Migrations/` `MigrationTests`, `MigrationHarness`, `PgvectorVersionTests`; `Model/` `CascadeDeleteTests`; `Indexing/` `IndexerTests`, `IndexerSafetyTests`, `IndexContext`
      - **Docs (3):** ADR 0005, `docs/tasks.md`, `AGENTS.md`
    - Risks:
      - **Roslyn setup:** the test must handle implicit usings, `#if` and generated code. Prove this on both frameworks before writing the rules. If it fails, stop and ask.
      - **Not included:** new projects, new interfaces, custom chunkers, or folders for T03 and later.

- [x] **T03: Tenant-safe vector search**

  Search returns ranked chunks and respects the application's query filters.

  - Requirements: RET-1, RET-2, RET-3, RET-5, EMB-3 (queries), EMB-4 (query side)
  - Depends on: T02, T13
  - Estimated files: 18
  - Acceptance criteria:
    - Returns chunk text, source key, score and citation details, best first. *Integration, with known vectors.*
    - Result count and minimum score are respected. *Integration.*
    - With two tenants and soft delete, no foreign or deleted row is returned, even if it is the closest match. *Integration.*
    - A LINQ filter on the source entity narrows results and cannot widen them. *Integration.*
    - A selective filter on a large table still returns the requested count, using the HNSW index and iterative scans. *Integration: check results and query plan.*
    - Chunks from another model are never compared. *Integration.*
    - Query options reach the generator. *Unit.*
    - The documentation says that results are incomplete after a model change until re-indexing finishes. *Reviewer check.*
  - Non-goals: hybrid search, reranking, fuzzy search.
  - ADR: retriever API, score definition.
  - Plan (approved 2026-12-31):
    - Approving this plan also approves:
      - **ADR 0006 (new):** retriever API and score definition, as described below.
      - **ADR 0005 (amend):** a new `Search` group that may use `Model`, `Setup` and `Embedding`.
    - Public API:
      - **Call:** `IRagRetriever.SearchAsync<Product>("hiking boots", options, cancellationToken)`; `options` is optional.
      - **`RagSearchOptions<TEntity>`:** `Count` (default 5, at least 1), `MinimumScore` (default none), `Filter` (a LINQ expression on the entity).
      - **`RagSearchHit`:** `Text`, `SourceKey`, `Score`, and for citations `EntityName`, `Column`, `Position`. One row can give several hits.
      - **Score:** cosine similarity, 1 minus the distance, from -1 to 1. Higher is better.
      - **`QueryOptions(...)`:** added next to `DocumentOptions(...)` for the embedding call.
    - Decisions:
      - **The retriever is scoped** and uses the caller's own `DbContext`. A new scope, as the indexer uses, could lose the signed-in tenant. (RET-2)
      - **Filters can only narrow.** I expect EF to apply `IgnoreQueryFilters()` inside a caller's filter to the whole query, which would expose other tenants. Such a filter is rejected, also when it comes from a captured query. (RET-3)
      - **One model only.** Search reads only chunks of the current model. Query options without a `ModelId` inherit the document one; a different one is an error. (EMB-4)
      - **Iterative scans:** `SET LOCAL hnsw.iterative_scan = strict_order` in a short transaction. Inside the caller's transaction, the old value is restored afterwards. (RET-5)
      - **Minimum score is applied after the top results are read.** The result is the same, and a high minimum does not cause a long index scan.
    - Steps:
      1. **Check first, on both EF versions:** the EF join uses the HNSW index for `vector` and `halfvec`, and how `IgnoreQueryFilters()` in a filter behaves. If the index is not used, stop and ask.
      2. Write both ADR changes, then add the public types and query options.
      3. Extend `RagEmbedder` for queries: model rule and vector size check. Embed before opening a transaction.
      4. Build `Search`: source set, caller filter, join to chunks, model filter, order by distance, take `Count`. Support `EnableRetryOnFailure`.
      5. Update the docs, then run build, both test projects and `dotnet format`.
    - Tests (.NET 10 and 11):
      - **Unit:** query options reach the generator; model inheritance and mismatch; invalid count; unregistered entity; group rules.
      - **Integration, results:** known vectors give the right order, scores and citation details; count and minimum score; `int`, `Guid`, renamed and converted keys; `halfvec`.
      - **Integration, isolation:** two tenants plus soft delete, where the closest match is foreign or deleted; a filter naming another tenant returns nothing; `IgnoreQueryFilters()` is rejected.
      - **Integration, large table:** the nearest rows belong to another tenant, yet the full count returns. Check the plan for the HNSW index, on pgvector 1.0.0 and on 0.8.0, where iterative scans are off by default.
      - **Integration, other:** chunks of a second model are never returned; search works inside a caller's transaction and with retries on.
      - **Reviewer check:** the README says results are incomplete after a model change until re-indexing finishes.
    - Files (about 26; the task estimated 18, the limit is 50):
      - **Public, `src/EFCore.Rag.Postgres` (7):** new `IRagRetriever`, `RagSearchOptions`, `RagSearchHit`; changed `RagEmbeddingOptions`, `RagBuilder`, `RagServiceCollectionExtensions`, `PublicAPI.Unshipped.txt`
      - **`Internal/` (5):** new `Search/RagRetriever`, `Search/RagEntitySearch`, `Search/RagFilterCheck`; changed `Embedding/RagEmbedder`, `Setup/RagRegistration`
      - **Unit tests (3):** new `Embedding/RagEmbedderTests`, `Search/RagRetrieverTests`; changed `DependencyRuleTests`
      - **Integration tests (4):** new `Search/SearchTests`, `Search/SearchIsolationTests`, `Search/SearchPlanTests`; changed `Indexing/IndexContext`
      - **Shared (1):** `FakeEmbeddingGenerator`, to set known vectors
      - **Docs (6):** ADR 0006, ADR 0005, `docs/tasks.md`, `README.md`, `CHANGELOG.md`, `AGENTS.md`
    - Limits and risks:
      - pgvector stops an iterative scan after 20,000 tuples by default, so an extremely selective filter can still return fewer. The README will say so; no setting for it yet.
      - **Not included:** hybrid search, reranking, fuzzy search, the agent tool (T06).
    - Change after the build (2027-01-01): the filter check no longer reads and rewrites the caller's filter. An interceptor that `UseRag` registers checks the query that EF Core compiles, because reviews kept finding ways to hide `IgnoreQueryFilters` from a check of the expression. Only a direct call is still rejected before the question is embedded. `Search/RagFilterCheck` in the file list above was replaced by `Setup/RagSearchGuard`. See [ADR 0006](decisions/0006-retriever-and-score.md).

- [x] **T14: Fewer integration test databases**

  After a run, the results are in one database per framework, with one schema per test.

  - Requirements: none. Test infrastructure only.
  - Depends on: T03
  - Acceptance criteria:
    - After a full run, the servers on ports 54320 and 54321 each have only `rag_tests_net10` and `rag_tests_net11` from the tests, and the server on port 54322 has none. *Check: list the databases after a run.*
    - Each test that does not use migrations has its own schema, named after the test, and its tables and rows stay after the run. *Check: list the schemas and read rows.*
    - A new run replaces the results of the previous run on the same framework only. *Check: run twice, and run one framework alone.*
    - All existing tests pass on both frameworks, with no assertion changed. *Integration.*
  - Non-goals: changes in `src/`, sharing tables between tests, keeping the data of migration tests.
  - ADR: none. No public API or database schema change.
  - Plan (approved 2027-01-02):
    - Decisions:
      - **One database per framework**, because runs on .NET 10 and .NET 11 can overlap.
      - **Schema through the connection string:** `Search Path` is the test schema, then `public`. The `vector` extension is installed once per database, in `public`.
      - **Tests that scaffold or apply migrations use a temporary database** (`MigrationTests`, `PgvectorVersionTests`, `CascadeDeleteTests`), because they install or change the extension, or use fixed schema names. Each such test replaces it, and it is dropped at the end of the run. Its data cannot be inspected afterwards.
    - Steps:
      1. Run the integration tests first, to have a baseline on both frameworks.
      2. `PostgresFixture`: recreate `rag_tests_net<major>` on first use of a server in a run. Add a method that creates a schema for a test and one that creates the temporary database. Keep the clear error when a server is not running.
      3. Create tables with `IRelationalDatabaseCreator.CreateTablesAsync` instead of `EnsureCreatedAsync`, which can skip creation when another schema already has tables.
      4. Limit `Sql.TablesAsync` and `Sql.IndexesAsync` to the current schema. Analyze only the filled tables in `SearchPlanTests.FillAsync`.
      5. Move the migration tests to the temporary database, and the other tests to schemas.
      6. Update the comments in `compose.yaml` and the fixture, and the commands in `AGENTS.md` if needed.
      7. Run build, unit tests, integration tests and `dotnet format`, then check the databases and schemas on all three servers.
    - Files (up to 16, limit 50):
      - **Integration tests (up to 13):** `PostgresFixture`, `Indexing/` `IndexContext`, `IndexerTests`, `IndexerSafetyTests`; `Migrations/` `MigrationTests`, `PgvectorVersionTests`; `Model/` `CascadeDeleteTests`; `Search/` `SearchTests`, `SearchIsolationTests`, `SearchFilterBypassTests`, `SearchPlanTests`, `SearchTransactionTests`, `SharedTypeSearchTests`
      - **Other (3):** `compose.yaml`, `AGENTS.md`, `docs/tasks.md`
    - Risks:
      - **Old databases:** the many `net10_*` and `net11_*` databases of earlier runs are not removed by the new fixture. `docker compose down -v` deletes them once.
      - **Hidden dependence on an empty database:** if a test fails only because it shares a database, move it to the temporary database and report it. Do not change its assertions.

- [ ] **T04: Background worker and sweep**

  A background worker fills existing rows.

  - Requirements: IDX-2, IDX-3, IDX-4, IDX-5, OPS-4
  - Depends on: T02 (the OPS-4 search test also needs T03)
  - Estimated files: 24
  - Acceptance criteria:
    - Starting the application populates existing rows. The sweep also catches raw SQL and `ExecuteUpdate` changes. *Integration.*
    - The sweep interval is configurable and can be turned off. *Unit, with a fake clock.*
    - Batch size, concurrency and rate limit are respected. *Unit, with a fake clock.*
    - Two workers never process the same row twice, using `FOR UPDATE SKIP LOCKED`. *Integration.*
    - Work abandoned by a stopped worker resumes. *Integration.*
    - Failures back off, then stay failed with the error. One bad row does not block others. *Unit and integration.*
    - Search returns the existing chunks while re-indexing changed text. *Integration.*
  - Non-goals: dry run, health check, database trigger.
  - ADR: worker options and claiming method.

- [ ] **T05: Mark rows on save**

  Saved rows become searchable automatically.

  - Requirements: IDX-1
  - Depends on: T04
  - Estimated files: 10
  - Acceptance criteria:
    - Insert and update mark the row pending in the same transaction, and rollback removes both. *Integration.*
    - Works with database-generated keys, and with sync and async saves. *Integration.*
    - Changing an unrelated column does not mark the row. *Integration.*
    - Saving makes no embedding call. *Integration: count fake model calls.*
    - A saved row becomes searchable without a sweep. *Integration, sweep off.*
  - Non-goals: detecting raw SQL on save, since T04's sweep covers it.
  - ADR: only if the public API changes.

- [ ] **T06: In-process agent tool**

  An agent can search through an in-process tool.

  - Requirements: AGT-1, AGT-2, AGT-4, AGT-5
  - Depends on: T03
  - Estimated files: 14
  - Acceptance criteria:
    - The schema exposes only query, count and developer-allowed filters. *Unit: check the JSON schema.*
    - Counts above the hard limit are capped. *Unit.*
    - Tenant or user values added to the arguments have no effect. *Integration, two tenants.*
    - Two concurrent requests from different tenants each see only their own rows. *Integration.*
    - Name and description are configurable per entity. *Unit.*
    - Results are marked as data and carry citations. Text that imitates the marker cannot break out of it. *Unit.*
  - Non-goals: MCP, agentic loop, write tools.
  - ADR: tool API and result format.

- [ ] **T07: Telemetry and privacy**

  Operators can see how search and indexing behave, without exposing text.

  - Requirements: OPS-1, OPS-3
  - Depends on: T03, T04
  - Estimated files: 15
  - Acceptance criteria:
    - Metrics cover search latency, result counts, tokens, pending rows and failures. *Unit and integration, with in-memory listeners.*
    - Row text, chunk text and questions are absent from logs, traces and metrics by default. *Integration: search all output for a marker string.*
    - The redaction hook runs before embedding, and the original value reaches neither the provider nor the chunk table. *Integration.*
    - The documentation shows which columns are sent to which provider. *Reviewer check.*
  - Non-goals: health check, dashboards.
  - ADR: redaction hook and metric names.

- [ ] **T08: Sample shop and chat agent**

  A sample shop has a chat agent that cites its sources.

  - Requirements: EMB-2 and the "Sample application" section
  - Depends on: T05, T06
  - Estimated files: 30. If planning goes over that, the context provider example moves to its own task.
  - Hosted provider: Microsoft Foundry (decided 2026-12-30). Its SDK is referenced by the sample only, never by the core package.
  - Acceptance criteria:
    - The shop has its own first migration. RAG arrives in a second one that leaves shop columns unchanged. *Integration.*
    - The agent answers with citations to real rows. *Integration, scripted chat model.*
    - Two tenants asking the same question get only their own products. *Integration.*
    - Chat and embedding models are configured separately, and a setting switches between Microsoft Foundry and Ollama. *Unit.*
    - One command starts PostgreSQL with pgvector. *CI step.*
    - The sample shows an Agent Framework context provider. *Builds in CI.*
  - Non-goals: user interface, chat history, MCP example.

- [ ] **T09: Retrieval quality gate**

  A pull request that makes retrieval worse fails.

  - Requirements: EVL-1, EVL-2 (embeddings), EVL-3, EVL-4
  - Depends on: T08
  - Estimated files: 28
  - Needs from the maintainer: a review of the dataset's grades, and an API key to record.
  - Acceptance criteria:
    - NDCG, recall and unlabelled results match hand-calculated values. *Unit.*
    - The dataset has about 50 versioned questions with graded row keys and expected answers, some unanswerable. Every key exists in the sample data. *Unit: validate the dataset.*
    - Embeddings are recorded to a few files. *Unit.*
    - Replay fails on a missing recording and cannot reach a live model. *Unit.*
    - A drop beyond the agreed margin fails the pull request, and one within it passes. *Unit, plus the CI run.*
  - Non-goals: LLM judges.
  - ADR: `EFCore.Rag.Evaluation` API.

- [ ] **T10: Recorded answer evals**

  Pull requests show answer-quality scores without calling a model.

  - Requirements: EVL-2 (chat and judge), EVL-7
  - Depends on: T09
  - Estimated files: 18
  - Needs from the maintainer: an API key to record.
  - Acceptance criteria:
    - Retrieval, Groundedness, Relevance, Coherence and Response Completeness run from recordings on pull requests. *CI, no model secrets.*
    - Changing the prompt or retrieved chunks fails until re-recorded. *Unit.*
    - Answer scores have a stored baseline, with changes visible in the diff. *Unit: baseline matches replay.*
    - The HTML report is a CI artifact, even when evals fail. *CI run.*
  - Non-goals: blocking on answer scores, Indirect Attack, agent evals.

- [ ] **T11: Live evals**

  The maintainer can measure quality with current models on demand.

  - Requirements: EVL-5, EVL-6, EVL-7 (live runs)
  - Depends on: T10
  - Estimated files: 8
  - Acceptance criteria:
    - Manual trigger only, using CI secrets. Pull requests from forks cannot start it. *Reviewer check of the workflow.*
    - The judge model is pinned, each question repeats, and mean and spread are reported. *Unit.*
    - The run stops at its spending limit. *Unit, fake costs.*
    - A low score reports a trend and does not block. *Unit.*
    - The HTML report is a CI artifact. *CI run.*
  - Non-goals: release gate, production sampling.

- [ ] **T12: Publish to NuGet from CI**

  The maintainer can publish the MVP preview packages from CI.

  - Requirements: none. It covers rule 8 in `AGENTS.md` and the publishing gap named in `workflow.md`.
  - Depends on: T07, T09 (both published packages exist). Do it last, after T11.
  - Estimated files: 8
  - Needs from the maintainer: a NuGet.org account with publishing set up for this repository.
  - Acceptance criteria:
    - Publishing runs only from a version tag, as the `release` skill expects, never from a pull request or an ordinary push. *Reviewer check of the workflow.*
    - Build, format check and all tests must pass before anything is published. *Reviewer check of the workflow.*
    - A mismatch between the release version and the package version stops the run. *CI dry run.*
    - `EFCore.Rag.Postgres` and `EFCore.Rag.Evaluation` are packed with license, readme, repository link and XML docs. The sample and tests are not packed. *CI: inspect the packages.*
    - A dry run does everything except the upload. *CI run.*
    - A packed package installs and builds in an empty .NET 10 and .NET 11 project. *CI step.*
  - Non-goals: publishing the first version, a stable 1.0 release, the MCP package.
