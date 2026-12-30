# 0002: Storage schema

## Status

Accepted, 2026-12-30. Amended 2026-12-30: the numbers of `Status`, and one vector size for indexing.

## Context

One source row can have many chunks, and the source table must not change (REG-1, REG-3). The worker in T04 needs to track progress, and adding its columns now avoids a second migration for users.

## Decision

Each registered entity gets its own chunk table and its own state table. `Product` gets `ProductRagChunks` and `ProductRagState`. The names come from the entity type name, and both tables go in the same database schema as the source table: `sales.Product` gets `sales.ProductRagChunks`.

**Chunk table: the searchable content**

- Columns: `SourceKey`, `Model`, `Position`, `Text`, `Embedding`
- Primary key: `SourceKey`, `Model`, `Position`
- `Embedding` is `vector` up to 2,000 dimensions and `halfvec` above that (REG-5)
- HNSW index on `Embedding` with cosine distance
- GIN full-text index on an expression over `Text`, with no extra column

**State table: the to-do list for indexing**

- One row per source row, with `SourceKey` as the primary key
- `Status`: waiting, being processed, done or failed, stored as an integer: 0 waiting, 1 being processed, 2 done, 3 failed. The indexer of [ADR 0004](0004-indexer-and-tokenizer.md) writes only 2
- `ContentHash` and `Model`: what was last indexed, so unchanged text is not embedded again
- `Attempts`, `NextAttemptAt`, `LastError`: retries and failures
- `ClaimedUntil`: when work abandoned by a stopped worker can be picked up again
- `UpdatedAt`
- Index on `Status`, `NextAttemptAt`
- No state row means "not indexed yet", so the migration does not fill the table for existing rows

`SourceKey` has the type of the source key. In both tables it is a foreign key to the source table with `ON DELETE CASCADE`. The cascade is always kept, whatever delete behaviour the application sets.

## Consequences

- Deleting a source row removes its chunks and state, including through raw SQL.
- Entities can have different key types. Separate tables would also allow different vector sizes, and a migration accepts them, but indexing requires one size for all entities of a context for now ([ADR 0004](0004-indexer-and-tokenizer.md)).
- Every registered entity adds two tables. One shared state table would mean fewer, but it could not have a foreign key, so deleted rows would need separate cleanup.
- Chunks from two models can exist side by side, which leaves room for the later part of EMB-4.
- The distance metric is fixed to cosine. Changing it means a new index.
- Changing the vector size of an entity needs a new migration. PostgreSQL rejects it while the chunk table still has rows, so the chunks must be cleared first and the text embedded again. The package does not do this automatically.
