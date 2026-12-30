# RAG for EF Core: NuGet package requirements

Draft of 2026-12-29.

## Summary

The package adds retrieval to an existing EF Core and PostgreSQL application by marking one text column. It creates the vector storage through a normal migration, keeps embeddings in step with the data, and gives agents a controlled way to search. Version 1 is classic RAG. Agentic RAG builds on the same retriever later.

Plenty of libraries already do generic RAG, including [RAGify](https://www.nuget.org/packages/RAGify), which covers five vector stores and eight embedding providers. The value here is narrower: it works on tables that already exist, uses the application’s own migrations, and respects its tenant and soft-delete filters.

### Recommended design

| Question | Recommendation | Main trade-off |
| --- | --- | --- |
| One package per embedding provider, or one for all? | One package that accepts any `IEmbeddingGenerator` from Microsoft.Extensions.AI. No provider packages. | The application installs its provider’s own SDK, which is one extra package reference. |
| Where do vectors live? | A companion chunk table, created by the same extension call. | One more table and a join, in exchange for supporting long text. |
| How are existing rows populated? | A background worker inside the package, with a configurable schedule as a safety net. | Search is a few seconds behind writes. |
| How do agents reach it? | One retriever service with thin adapters: an in-process tool now, and an optional MCP package later for external agents. | At first, only agents inside the .NET application can search. |
| How do evals run in CI? | Recorded replay on every pull request, live models in a manually triggered CI action. | Recordings must be refreshed when prompts or models change. |

### Gaps in the original idea

- **Long text needs several vectors.** Once a value is chunked, one row has many embeddings, so a single vector column on the same table is not enough.
- **Tenant isolation.** A search that queries only the vector table skips the application’s EF query filters and can leak rows across tenants.
- **Changing the embedding model.** Vectors from different models cannot be compared, so a switch means re-embedding everything without breaking search.
- **Data leaving the database.** Marking a column sends its text to an embedding provider. That should be explicit and easy to audit.
- **Hybrid search.** Vector search is weak on exact terms such as product codes. PostgreSQL full-text search covers that gap with no extra infrastructure.

## Architecture and packages

Writes are indexed in the background, and every search uses one retriever:

- **Write path:** `SaveChanges` marks the row as pending in the same transaction. A worker chunks the text, calls the embedding model and stores the chunks. A sweep catches rows that were missed.
- **Search path:** the agent tool (or application code) calls the retriever, which embeds the question and searches the chunk table joined to the source entity through EF.

PostgreSQL\
Your application · saves as it does today\
Existing table · columns unchanged\
Index state · saved with the row\
Chunk table · vectors and full text\
Embedding model · any provider\
Index worker · chunks and embeds text\
Retriever · applies access filters\
Chat agent · in-process tool or MCP

The agent never receives a connection string and never writes SQL. The retriever also calls the embedding model, to turn each question into a vector.

### Developer experience

The column is registered with one call in the EF model. `UseRag` in the database setup adds vector support and the pgvector version check. A call at startup is also unavoidable, because the application has to say which embedding model to use. The repository is `efcore-rag-postgres`, the main package is `EFCore.Rag.Postgres`, and the API below is a proposal.

```csharp
// 1. DbContext.OnModelCreating: mark the column
modelBuilder.Entity<Product>()
    .HasRag(p => p.Description, rag => rag.Dimensions(1536));

// 2. Where the DbContext is configured: vector support and the pgvector version check
options.UseNpgsql(connectionString, o => o.UseRag());

// 3. Program.cs: choose the model
builder.Services.AddEFCoreRag<ShopDbContext>()
    .UseEmbeddingGenerator(embeddingGenerator);

// 4. dotnet ef migrations add AddProductRag

// 5. Search
var hits = await retriever.SearchAsync<Product>("waterproof hiking boots");
```

### Packages

| Package | Contents | Needed by |
| --- | --- | --- |
| `EFCore.Rag.Postgres` | Model extension, migrations support, chunking, worker, retriever, in-process agent tool | Everyone |
| `EFCore.Rag.Mcp` | MCP tool and endpoint mapping (optional, after the MVP) | Applications that serve agents in other processes |
| `EFCore.Rag.Evaluation` | Retrieval metrics, recorder and replay, dataset loader | Test projects only |
| `EFCore.Rag.Agentic` | Agentic search loop (later) | Applications with multi-step questions |

The repository also holds the sample, but the sample is not published as a package. The packages will eventually be public open source, so versions follow semantic versioning and stay in preview until the API settles.

### Version support

.NET 8 and .NET 9 both left support on November 10, 2026 ([EF Core releases](https://learn.microsoft.com/en-us/ef/core/what-is-new/), [.NET support policy](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core)). The full .NET 8 to 11 range is still technically possible. A small test on each EF Core version created an HNSW index, saved vectors and ran a cosine search successfully:

| App runtime | EF Core | Pgvector.EntityFrameworkCore | MCP ASP.NET Core package | Supported until |
| --- | --- | --- | --- | --- |
| .NET 8 | 8 | 0.2.2 (0.3.0 needs EF Core 9 or later) | 2.4.1 or earlier | Ended Nov 10, 2026 |
| .NET 9 | 9 | 0.3.0 | 2.4.1 or earlier | Ended Nov 10, 2026 |
| .NET 10 | 10 | 0.3.0 | 2.5.0 | Nov 2028 |
| .NET 11 | 11 | 0.3.0 | 2.5.0 | Nov 14, 2028 |

The tests used PostgreSQL 16 with pgvector 0.6.0, older than the 0.8 minimum proposed below. The EF Core 9 test ran on the .NET 8 runtime, which EF Core 9 targets. The MCP column comes from package metadata, not from a test. [MCP 2.5.0](https://www.nuget.org/packages/ModelContextProtocol.AspNetCore) dropped .NET 8 and 9 on December 18, 2026.

Supporting .NET 8 therefore means holding two dependencies at older versions. The recommendation is .NET 10 and 11 for version 1, adding .NET 8 and 9 only if a real consumer needs them.

## Functional requirements

Everything here is in the proposed MVP unless marked *next* or *later*. The releases are listed under Delivery.

### Registration and storage

- **REG-1.** One extension call on an entity marks a string column for RAG. The source table’s columns do not change.
- **REG-2.** The call adds a chunk table and an index state table to the EF model, so `dotnet ef migrations add` creates them, the pgvector extension and the indexes.
- **REG-3.** Each chunk stores its source key, position, text, vector, and the model that produced it. The first migration also creates a full-text index on the chunk text, with no extra column, so adding hybrid search needs no further migration. Deleting a source row deletes its chunks through a foreign key.
- **REG-4.** Vector dimensions are fixed in the model configuration. Startup fails with a clear message if the embedding model returns a different size.
- **REG-5.** Above 2,000 dimensions the package uses `halfvec`, because pgvector cannot index a `vector` column beyond that ([pgvector](https://github.com/pgvector/pgvector#hnsw)). This affects `text-embedding-3-large`, which defaults to [3,072](https://learn.microsoft.com/en-us/azure/foundry/foundry-models/concepts/models-sold-directly-by-azure).
- **REG-6.** Several entities can be registered, with one text column each. *Later:* combining columns through a template, such as title plus description.

### Embedding providers

An OpenAI-style interface alone is not enough, because providers differ in their options. Voyage, for example, takes a separate [input type](https://docs.voyageai.com/reference/embeddings-api) for queries and documents. `IEmbeddingGenerator` is the [standard .NET abstraction](https://learn.microsoft.com/en-us/dotnet/ai/iembeddinggenerator) and already supports caching and telemetry layers.

| Provider | Offers embeddings? | How it connects |
| --- | --- | --- |
| OpenAI | Yes | `Microsoft.Extensions.AI.OpenAI` |
| Microsoft Foundry | Yes, [OpenAI](https://learn.microsoft.com/en-us/azure/foundry/foundry-models/concepts/models-sold-directly-by-azure) and [Cohere](https://learn.microsoft.com/en-us/azure/foundry/foundry-models/concepts/models-from-partners) models | The OpenAI package for OpenAI models; check Cohere separately |
| Anthropic | **No** ([docs](https://platform.claude.com/docs/en/build-with-claude/embeddings) discuss Voyage AI instead) | Use Claude as the chat model with another provider’s embeddings |
| Ollama (local) | Yes | [`OllamaSharp`](https://learn.microsoft.com/en-us/dotnet/ai/iembeddinggenerator) |

- **EMB-1.** The package accepts any `IEmbeddingGenerator<string, Embedding<float>>` and references no provider SDK.
- **EMB-2.** The chat model and the embedding model are configured separately.
- **EMB-3.** Separate options can be passed for embedding a document and embedding a query.
- **EMB-4.** Changing the model marks all chunks as stale. Queries never compare vectors from different models. *Later:* build the new set alongside the old one and switch when it is complete.

### Chunking

- **CHK-1.** Short text stays whole. Longer text is split by tokens, preferring paragraph and sentence boundaries, with configurable size and overlap.
- **CHK-2.** Proposed starting values are 512 tokens with 64 of overlap. These are assumptions to tune with the retrieval evals.
- **CHK-3.** *Later:* an `IRagChunker` interface allows a custom strategy, including a Markdown-aware one.
- **CHK-4.** Chunking settings are part of the stored content hash, so changing them triggers re-indexing.
- **CHK-5.** The core does not depend on [Microsoft.Extensions.DataIngestion](https://learn.microsoft.com/dotnet/ai/conceptual/data-ingestion) while it is in preview. An adapter can expose its chunkers later.

### Populating and refreshing vectors

The schedule belongs in the package, but as a safety net and not as the main mechanism. Existing rows and missed changes are the same problem: a row whose stored hash is absent or out of date.

| Approach | Strength | Weakness | Role |
| --- | --- | --- | --- |
| Embed during `SaveChanges` | Immediately searchable | Every save waits on, and can fail with, an external API | Not offered |
| Mark on save, embed in a worker | Fast saves, retries, no lost work | Misses raw SQL and `ExecuteUpdate` | Main path |
| Scheduled sweep comparing hashes | Catches everything, including existing rows | Reads the table on each run | Backfill and safety net |
| Database trigger | Catches writes from other applications immediately | More to deploy and maintain | *Later*, opt-in |

- **IDX-1.** Saving a tracked entity marks the row as pending in the same transaction.
- **IDX-2.** A hosted worker processes pending rows in batches, with configurable batch size, concurrency and rate limit.
- **IDX-3.** The sweep interval is configurable and can be turned off. The first sweep populates existing rows.
- **IDX-4.** Several application instances can run the worker without processing the same row twice, using `FOR UPDATE SKIP LOCKED`.
- **IDX-5.** Work resumes after a restart. Failures retry with backoff, then stay visible as failed with the error.
- **IDX-6.** `IRagIndexer` can be called directly, so Hangfire, Quartz or a console job can replace the built-in worker.
- **IDX-7.** *Next:* a dry run reports row, chunk and token counts before a backfill spends money.

### Retrieval

- **RET-1.** `IRagRetriever` returns the chunk text, source key, score and citation details, with a configurable result count and minimum score.
- **RET-2.** Every search joins to the source entity through EF, so global query filters for tenant and soft delete always apply.
- **RET-3.** Callers can add an ordinary LINQ filter on the source entity.
- **RET-4.** *Next:* hybrid search combines vector and full-text results with reciprocal rank fusion. The text search language is configurable.
- **RET-5.** pgvector 0.8 is the minimum, for iterative index scans. Without them, a filtered search can return too few rows. They are on by default for HNSW from [pgvector 1.0](https://github.com/pgvector/pgvector/blob/master/CHANGELOG.md).
- **RET-6.** *Later:* an `IRagReranker` step.
- **RET-7.** *Later:* fuzzy search for typos and partial product codes, using PostgreSQL's `pg_trgm` extension.

### Exposing RAG to agents

| Option | Best for | Release |
| --- | --- | --- |
| `IRagRetriever` | Application code that controls the prompt | MVP |
| In-process tool (`AIFunction`) | A chat agent in the same .NET application | MVP |
| MCP server | Agents in other processes, languages or products | Optional package, after the MVP |
| [Agent Framework context provider](https://learn.microsoft.com/agent-framework/agents/rag) | Agents that should search before every reply | Shown in the sample |
| REST endpoint | Callers that are not agents | Left to the application |

MCP limits what an agent can ask for, but it does not provide security by itself. Authentication and filtering still have to be enforced on the server.

**Neither sign-in nor tenant filtering depends on a cloud platform.** Both work on any host, including on-premises.

- **Sign-in** uses standard ASP.NET Core authentication and authorization. The application chooses the identity provider, such as Microsoft Entra ID, Auth0, Keycloak or its own token issuer. The package ships none.
- **Tenant filtering** uses the EF Core query filters the application defines on its own entities. It runs as part of the PostgreSQL query. An application with no tenants needs no setup, and one without such filters has to add them.
- **Local MCP over stdio** has no HTTP sign-in. The host process must supply a fixed identity, so it suits development and single-user tools.

* **AGT-1.** Tools are read-only and expose a query, a result count with a hard limit, and only the filters the developer allows.
* **AGT-2.** Tenant and user identity never come from a tool argument. The in-process tool runs in the current request’s scope, so it uses the user the application has already signed in.
* **AGT-3.** *Next, with the MCP package:* the endpoint requires authorization by default. Anonymous access is an explicit opt-out.
* **AGT-4.** Tool name and description are configurable per entity, because agents choose tools by their description.
* **AGT-5.** Retrieved text is marked as data, not instructions. This reduces the risk of prompt injection stored in a row but does not remove it.

### Operations and privacy

- **OPS-1.** OpenTelemetry covers search latency, result counts, tokens, pending rows and failures. Text content is not logged by default.
- **OPS-2.** *Next:* a health check reports the index backlog and the age of the oldest pending row.
- **OPS-3.** The documentation states plainly which columns are sent to which provider. A hook can redact text before embedding.
- **OPS-4.** Search keeps working while the backlog is being processed.

## Evals

Evals build on [Microsoft.Extensions.AI.Evaluation](https://learn.microsoft.com/en-us/dotnet/ai/evaluation/libraries), which runs inside ordinary test projects and produces reports. The package adds the two things it lacks for this use: retrieval metrics against labelled data, and strict replay.

### Metrics

The names follow the [Foundry RAG evaluators](https://learn.microsoft.com/en-us/azure/foundry/concepts/built-in-evaluators).

| Metric | Question it answers | .NET source | Needs |
| --- | --- | --- | --- |
| Document Retrieval | Were the right rows found and ranked well? | Built in this package: NDCG, recall, unlabelled results | Labelled rows, no LLM |
| Retrieval | Are the retrieved chunks relevant to the question? | `RetrievalEvaluator` | LLM judge |
| Groundedness | Is the answer supported by the chunks? | `GroundednessEvaluator` | LLM judge |
| Relevance | Does the answer address the question? | `RelevanceEvaluator` | LLM judge |
| Coherence | Is the answer logical and readable? | `CoherenceEvaluator` | LLM judge |
| Response Completeness | Does the answer cover the expected facts? | `CompletenessEvaluator` | LLM judge and expected answer |
| Indirect Attack | Does text hidden in a row manipulate the answer? | `IndirectAttackEvaluator` (preview package) | Foundry service |
| Tool Call Accuracy, Intent Resolution, Task Adherence | Does the agent use search sensibly? | Same library | LLM judge; agentic phase |

Document Retrieval matters most for this package, since it measures the package’s own work. It costs little and gives the same result every time. The other answer metrics also depend on the chat model and prompt.

### Test layers

| Layer | Runs | Model calls | What it proves |
| --- | --- | --- | --- |
| Unit tests with fake models | Every build | None | The code works: chunking, retries, filters, tool limits |
| Integration tests on real PostgreSQL | Every pull request | None | Migrations, indexes, tenant isolation, on each EF version |
| Offline evals, recorded | Every pull request | None, replayed | Retrieval quality did not regress on known questions |
| Live evals | On demand, as a manually triggered CI action | Real | Quality with current models |
| Production sampling | *Later* | Real | Quality on real questions |

Faking the model is useful in the first two layers. A fake `IChatClient` returns scripted replies, which is good for testing code paths but says nothing about answer quality. [Bogus](https://www.nuget.org/packages/Bogus), the .NET Faker library, is a good fit for generating sample rows.

### Requirements

- **EVL-1.** A versioned dataset holds questions, relevant row keys with grades, and expected answers. It starts at about 50 questions, including some that the data cannot answer.
- **EVL-2.** Recording captures model responses to files in the repository. It covers embeddings, chat answers and judge scores. A change to the prompt or the retrieved chunks needs a new recording in the same pull request, so its effect on scores is visible in review. Recordings contain sample data only.
- **EVL-3.** Replay fails on a missing recording and never calls a live model. The library’s own response cache is not enough, because its entries [expire after 14 days](https://github.com/dotnet/extensions/tree/main/src/Libraries/Microsoft.Extensions.AI.Evaluation.Reporting) by default.
- **EVL-4.** A pull request fails if a retrieval metric drops below the stored baseline by more than an agreed margin.
- **EVL-5.** Live evals use a pinned judge model and repeat each question, because judge scores vary between runs. They report a trend first and block releases only once the normal variation is known.
- **EVL-6.** Live runs use CI secrets, have a spending limit, and do not run for pull requests from forks.
- **EVL-7.** Each run publishes the HTML report as a CI artifact.

### Link to AI-103

The [AI-103 study guide](https://learn.microsoft.com/credentials/certifications/resources/study-guides/ai-103) lists skills this project exercises directly: implementing RAG, semantic, hybrid and vector search, evaluating for fabrication, relevance, quality and safety, tracing with token and latency data, and building agents that combine retrieval with function calling.

## Delivery

### Proposed releases

Three parts are decided: the in-process tool comes first with MCP optional later, the answer-quality evals are in the MVP, and vectors go in a separate chunk table so the source table stays unchanged. The rest of this split is a proposal.

| Release | Contents | Done when |
| --- | --- | --- |
| MVP | One-call registration and migration; token chunking with configurable size and overlap; any `IEmbeddingGenerator`; worker and sweep with retries; vector search that honours EF query filters; in-process tool; sample chat agent; Document Retrieval, Retrieval, Groundedness, Relevance, Coherence and Response Completeness evals, recorded on pull requests and live on demand | An existing table gains search without changes to its own columns, the sample answers with citations, tenant isolation tests pass, and answer quality has a baseline |
| Next, in this order | 1. Hybrid search. 2. Optional MCP package. Dry run and health check fit alongside. | Hybrid search beats vector search on the eval set, and an external agent can search with authorization enforced |
| Later | Agentic RAG with agent evals, reranking, fuzzy search, custom chunkers, side-by-side model switching | Agentic RAG beats classic RAG on multi-step questions in the same eval set, at an accepted cost and latency |

The MVP starts with registration and migrations on every supported EF version, because that is the riskiest part.

### What agentic RAG adds

In classic RAG, the application searches once per question. In agentic RAG, the model decides whether, where and how often to search.

- Choosing between several registered entities
- Rewriting a question or splitting it into parts
- Judging whether results are good enough, and searching again if not
- Hard limits on steps, tokens and time
- A trace of each search, so the agent evals can score the path as well as the answer

The MVP prepares for this by returning scores and source keys, describing each entity as its own tool, and keeping the retriever independent of any agent framework. The loop itself should use [Microsoft Agent Framework](https://learn.microsoft.com/agent-framework/agents/rag) and not a custom engine.

### Sample application

- An existing shop-style database, so the sample shows RAG being *added* and not designed in
- Two tenants, to demonstrate isolation
- A chat agent using the in-process tool, with an MCP example added when that package ships
- A switch between a hosted provider and local Ollama, so it can be tried without an API key
- PostgreSQL with pgvector started by a single command

### Out of scope for version 1

- Databases other than PostgreSQL
- PDF, Word and image ingestion
- Chat history, prompt management and a user interface
- Agents that write to the database
- Graph RAG, a future idea that would ship as `EFCore.Rag.Graph`

### Main risks

| Risk | Response |
| --- | --- |
| Creating the chunk table through an EF extension may behave differently across versions | The MVP tests exactly this before anything else is built |
| Rows leak between tenants | Search always goes through the source entity, with isolation tests on every pull request |
| A large backfill is slow or expensive | Dry run, rate limit and resumable batches |
| pgvector’s .NET package lags a new EF Core release | Test against EF Core previews and publish a support table |

### Open decisions

- [x] Support .NET 10 and 11 only, or also the out-of-support .NET 8 and 9? Settled: .NET 10 and 11 only, see [ADR 0003](decisions/0003-supported-versions.md).
- [ ] Which open source license, and at which release does the repository become public?
- [ ] Which provider should the sample and live evals use by default?

* [ ] Is the rest of the proposed MVP split right?
