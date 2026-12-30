# 0004: Indexer and registration API, tokenizer

## Status

Accepted, 2026-12-30.

## Context

An application has to say which embedding model to use, and has to be able to index its rows without the background worker (IDX-6). Long text has to be split by tokens (CHK-1), and a wrong vector size has to stop startup (REG-4). Extends [ADR 0001](0001-registration-api.md).

## Decision

**Setup**

```csharp
services.AddEFCoreRag<ShopDbContext>()
    .UseEmbeddingGenerator(generator, o => o.DocumentOptions(new() { ModelId = "..." }));
```

- `AddEFCoreRag<TContext>` also applies `UseRag` to the context's options. The context must be registered with dependency injection.
- One context per application for now. A second one is an error.
- The core package takes any `IEmbeddingGenerator<string, Embedding<float>>` and references no provider SDK (EMB-1).

**Indexer**

- `IRagIndexer.IndexAsync<TEntity>()` indexes one table and `IndexAsync()` all of them. Both return how many rows were indexed, unchanged and skipped.
- Indexing ignores all query filters, so it covers every tenant and soft-deleted rows. Search still applies the filters.

**Chunk settings**

- `ChunkSize` (default 512, at least 1) and `ChunkOverlap` (default 64, from 0 to below the size) in `HasRag`. Changing them needs no migration.
- Chunks prefer to end at paragraphs, then sentences. The overlap counts towards the size.

**Tokenizer**

- `Microsoft.ML.Tokenizers` with the `cl100k_base` data package, which works offline (CHK-5). There is no dependency on `Microsoft.Extensions.DataIngestion`.

**What counts as current**

- The model name comes from the document options, else from the generator's metadata. Without either, indexing fails.
- A row is current if the stored model and a SHA-256 of its text, chunk settings, tokenizer, dimensions and an internal chunker version match. Nothing is written just to mark a row as stale.

**Size check**

- All registered entities of a context need the same dimensions. Mixed sizes stop startup, or the first indexing call without a host, before the provider is called.
- At host startup, one fixed word is embedded with the document options and its size is compared with the configured dimensions. A mismatch stops startup. If the provider cannot be reached, or does not answer within 10 seconds, a warning is logged and startup continues. Cancelling startup cancels the check.
- Without a successful check at startup, the first indexing call checks before it writes.

## Consequences

- Token counts are approximate for models that are not from OpenAI. A custom tokenizer can be added later.
- Changing a document option other than the model or the configured dimensions does not mark rows as stale.
- Text of all tenants and of soft-deleted rows is sent to the embedding provider.
- One generator serves every registered entity, so all of them need the dimensions that it returns. `HasRag` and migrations still accept different sizes, as [ADR 0002](0002-storage-schema.md) describes.
- Every start of a host makes one small call to the provider, and waits at most 10 seconds for it.
- Changing the tokenizer or the chunker version later re-indexes every row.
- A long run of text without spaces is cut between tokens, which can separate a Thai vowel or tone mark from its consonant. Fixing this later raises the chunker version.
