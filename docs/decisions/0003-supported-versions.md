# 0003: Supported versions

## Status

Accepted, 2026-12-30.

## Context

.NET 8 and 9 left support on November 10, 2026. Supporting them would hold dependencies at older versions. Filtered vector search needs iterative index scans, which arrived in pgvector 0.8 (RET-5).

## Decision

- .NET 10 with EF Core 10, and .NET 11 with EF Core 11. Package versions are set per target framework.
- pgvector 0.8 or later.

## Consequences

- Applications on .NET 8 or 9 cannot use the package. Support can be added if a real consumer needs it.
- Migrations and queries are tested on both EF Core versions.
- Integration tests run on pgvector 1.0.0. The migration is also tested on 0.8.0, which must work, and on 0.7.4, which must fail with a clear error.
