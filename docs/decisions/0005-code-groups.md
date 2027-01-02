# 0005: Code groups and their dependencies

## Status

Accepted, 2026-12-31. Amended 2026-12-31: the `Search` group.

## Context

All internal types were in one folder, `Internal/`. Search and the background worker add more of them, so contributors need to find code by feature, and the features should not grow into each other. Builds on [ADR 0004](0004-indexer-and-tokenizer.md).

## Decision

Internal types of the core package are in one of seven groups under `Internal/`. Each namespace matches its folder.

| Group | Contents | May use |
| --- | --- | --- |
| `Model` | What `HasRag` adds to the EF model, and the names it uses | none |
| `Migrations` | The SQL of migrations | `Model` |
| `Setup` | What `UseRag` and `AddEFCoreRag` configure | `Model`, `Migrations` |
| `Chunking` | Splitting and hashing text | none |
| `Embedding` | Calls to the embedding generator | `Model`, `Setup` |
| `Indexing` | Indexing rows | `Model`, `Setup`, `Chunking`, `Embedding` |
| `Search` | Searching the indexed rows | `Model`, `Setup`, `Embedding` |

- Every group may use the public types in the project root. The public types keep their namespaces.
- `Chunking` does not use EF Core, Npgsql or pgvector.
- A new group needs its own list before any code can go in it.
- A unit test enforces these rules. It compiles the source with Roslyn, a dependency of the unit test project only, so that it also sees method bodies and constants. A tool that reads the compiled assembly would miss constants, because the compiler copies their values.

## Consequences

- A new dependency between groups is a visible change to the list in the test and in this record.
- The test leaves out the source generators. It ignores only the missing bodies of `[LoggerMessage]` and `[GeneratedRegex]` methods, so code that needs another generator fails the test until the test handles it.
- No change to the public API, the database schema or behavior.
