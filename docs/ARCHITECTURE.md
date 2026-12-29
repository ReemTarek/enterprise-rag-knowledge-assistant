# Architecture (stub)

Source: docs/superpowers/specs/2026-11-18-enterprise-rag-design.md section 5. Decisions: see docs/ARCHITECTURE_DECISIONS/.

Onion layers: `Domain <- Application <- Infrastructure <- API / Worker`; `Shared` holds integration-event contracts and option types.

```
src/  EnterpriseRag.{Domain,Application,Infrastructure,API,Worker,Shared}
tests/ EnterpriseRag.{Domain.Tests,Application.Tests,Infrastructure.Tests,API.IntegrationTests,Architecture.Tests}
frontend/enterprise-rag-web     docs/
```

## Implemented in Phase 1
- Health endpoints: `/health/live` (liveness) and `/health/ready` (readiness, includes SQL Server check).
- Correlation id middleware (sanitised inbound header, echoed on the response, attached to logs) and Serilog logging.
- Global exception handling returning RFC 7807 ProblemDetails.
- Persistence base: EF Core `AppDbContext`, audit fields, soft delete with global query filter, initial migration; validated typed options (`ValidateOnStart`).

To be expanded as phases land.

## Implemented in Phase 4 (RAG)
Details: [RAG_PIPELINE.md](RAG_PIPELINE.md) (flow, states, failure codes, knobs, operations), [AI_PROVIDER.md](AI_PROVIDER.md) (Ollama), ADR 0002.

```
upload (API) --> SQL: Document / DocumentVersion (Uploaded) + file in storage
                                   |
        Worker: SqlIngestionQueue.ClaimNext --> IndexDocumentVersionHandler
                extract (PdfPig / DOCX / TXT) -> normalise -> chunk -> embed (Ollama, bge-m3) -> upsert (Qdrant) -> chunk rows (SQL) -> Indexed
                                   |
question (API) --> AnswerQuestionHandler: access (IAccessPolicy) -> RetrievalService
                embed question -> Qdrant search (filter: this knowledge base + active) -> re-validate EVERY hit in SQL
                -> PromptBuilder (rules + delimited untrusted context) -> one chat call (qwen3:8b) -> keep valid [n] markers -> cited answer
```
- **SQL is the authority, the vector index is a search aid.** Which version of a document is queryable is `Document.IndexedVersionId`; Qdrant's `isActive` flag is only a filter hint that cannot be flipped atomically across many points, so every hit is checked against SQL (document live, in that knowledge base, version = `IndexedVersionId`, version `Indexed`). Pinned by the access matrix on real SQL and real Qdrant (`RetrievalAccessMatrixTests`).
- **One collection per embedding model and dimension** (`IndexConfiguration`: Building, Active, Retired). A model change is a rebuild into a new collection by the Worker, never a mixture; meanwhile questions are refused with 503 `index_mismatch`.
- **The API never writes vectors.** Only the Worker registers `AddIndexing()`; the API registers `AddAnswering()` (read-only retrieval and the answer use case) plus the Ollama and Qdrant adapters. Neither Ollama nor Qdrant is contacted at startup or by `/health/ready`.
- **Hosts and networks.** `api` (backend, frontend, egress), `worker` (backend, egress), `vectordb` (backend only, no published port); Ollama runs on the host (`host.docker.internal`), see INFRASTRUCTURE.md and SECURITY.md (egress trade-off).
- **No chat UI yet** (Phase 5, by owner decision): the answer endpoint is API-only. Streaming, conversations and history are Phase 5.
