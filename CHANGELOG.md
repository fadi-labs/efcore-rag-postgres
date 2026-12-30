# Changelog

Notable changes to the published packages. Versions follow [semantic versioning](https://semver.org) and stay in preview until the API settles.

## Unreleased

### Added

- `HasRag` marks a string column for RAG, and a normal migration creates the chunk table, the index state table, the pgvector extension and the indexes.
- `UseRag` adds vector support. A migration fails with a clear error if pgvector is older than 0.8.
