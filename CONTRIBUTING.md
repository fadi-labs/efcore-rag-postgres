# Contributing

## Commands

- Build: `dotnet build`
- Unit tests: `dotnet test tests/EFCore.Rag.Postgres.Tests`
- Integration test databases: `docker compose up -d --wait`. After a run, the results are in `rag_tests_net<major>` with one schema per test, and `docker compose down -v` deletes them.
- Integration tests (real PostgreSQL through Docker, synthetic data): `dotnet test tests/EFCore.Rag.Postgres.IntegrationTests`
- Format: `dotnet format`

## Pull requests

A pull request changes at most 50 files, tests included.

## Commits

`<type>(<scope>): <description>`, lowercase, imperative, 72 characters or fewer. Types: feat, fix, docs, refactor, test, ci, build, chore, perf.
