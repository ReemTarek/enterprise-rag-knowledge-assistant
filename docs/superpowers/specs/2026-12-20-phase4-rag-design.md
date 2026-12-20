# Phase 4 Design: RAG Pipeline and Grounded Answers

Status: draft for approval, 2026-12-20. Builds on the approved master design
(`2026-11-18-enterprise-rag-design.md`, sections 5, 7, 11b, 11c) and ADR 0002 (Ollama). This document records
what Phase 4 delivers and the decisions made for it; it does not repeat the master design.

## Intent and why

Phase 3 lets members upload PDF, DOCX and TXT files into knowledge bases. They stop at status `Uploaded` and
nothing can be asked about them. Phase 4 makes those documents searchable and answerable: after an upload the
system extracts the text, splits it into chunks, embeds them, and stores the vectors; a new endpoint then answers
a question using only chunks from knowledge bases the caller may read, with citations. The defining requirement
is unchanged from the master design: no chunk, hit, answer or citation may reach a user who is not entitled to it.
The documents and questions are in Arabic, English and German.

## Goals

- Documents move `Uploaded -> Processing -> Indexed | Failed` automatically, with retry and no duplicate vectors.
- `POST` answer endpoint: grounded answer in the question's language, with citations that map to retrieved chunks
  (document title, version, page for PDF, heading for DOCX).
- "Insufficient information" is returned without calling the chat model when no chunk passes the score threshold.
- Embedding model is multilingual (`bge-m3`, 1024 dimensions), chosen from measurement on an Arabic/English/German
  golden set against `nomic-embed-text`. The two never share an index.
- Replacing or deleting a document updates the index: old version answers until the new one is `Indexed`, then one
  atomic switch; deletion removes vectors.
- Carried Phase 3 items done first: widen the duplicate-hash index beyond `Uploaded` status (new migration plus
  a test), cap real inflated bytes when reading DOCX/zip content (declared zip sizes are attacker-controlled),
  and sweep orphaned `rag-*.tmp` files.
- Evidence: a golden Q&A set in the three languages, an access-control test matrix for retrieval, and a measured
  comparison of embedding models, recorded in docs.

## Non-goals

- No conversations, history or streaming (Phase 5). The answer endpoint is stateless and returns the full answer.
- No chat or "Ask" UI. Phase 4 is API-only; a simple ask box arrives with the Phase 5 chat screen. The master
  design (section 11b) placed "chat in 4"; this is a deliberate deviation chosen by the project owner.
- No RabbitMQ, MassTransit, outbox or Hangfire (Phase 6), no Redis (Phase 7), no notifications (Phase 8).
- No hybrid keyword search, reranking or query rewriting. Add only if the golden set shows dense search is not enough.
- No OCR for scanned PDFs (a PDF without extractable text becomes `Failed` with a clear reason).
- No cloud or paid services. Ollama and Qdrant run locally.

## Anti-goals (failure even if it "works")

- Any cross-knowledge-base or cross-user leak through search, citations, error messages or logs.
- An answer that states facts not present in the retrieved chunks, or a citation that does not map to a retrieved chunk.
- Two embedding models, or two dimensions, in one collection.
- Duplicate vectors after a retry, or vectors left behind after delete or replace.
- Document text or questions written to logs, or sent anywhere except the local Ollama and Qdrant.
- The prompt being steerable by document content (prompt injection) into revealing other data or ignoring the rules.

## Constraints

- .NET 11 Onion architecture: ports in Application (`IEmbeddingService`, `IChatCompletionService`, `IVectorStore`,
  `IDocumentProcessor`, `IIngestionQueue`), implementations in Infrastructure; architecture tests must hold.
- Ollama runs natively on the host (`localhost:11434`, `host.docker.internal:11434` from containers). Measured on the
  owner's machine (RTX 5050 laptop, 8 GB VRAM, 15.7 GB RAM): `bge-m3` (0.66 GB loaded) and `qwen3:8b` (5.58 GB) fit
  together; chat context should stay near 4-8k tokens; one Ollama host is the bottleneck, so chat requests need a
  concurrency limit. The first request after an idle period is slow (model load) and callers must tolerate it.
- Qdrant runs in Docker Compose, port bound to `127.0.0.1`, with a named volume. Docker Desktop was needed for it.
- Central package management and `TreatWarningsAsErrors`; NuGet advisories fail the build; new packages are checked.
- Scale targets from the master design: about 50 users, about 20 concurrent chats, about 500 documents per knowledge
  base, 25 MB maximum file.
- No secrets in git; Qdrant and Ollama endpoints come from configuration.

## Approaches considered

### Where indexing runs

- **A. The Worker polls SQL for `Uploaded` versions and claims them with a database lock (chosen).** The SQL row
  is the queue (`IIngestionQueue`, SQL-backed). Survives restarts, supports retries, and Phase 6 can replace the
  polling with RabbitMQ consumers without touching the processing code. Cost: a few seconds before processing starts.
- B. The upload request does the work. Simple, but large files would hold the response for minutes and a crash
  loses the work. Rejected.
- C. Install RabbitMQ and MassTransit now. It is the end state, but it is heavy infrastructure for one machine and
  Phase 6 is planned for it. Rejected for now.

### Index layout and access control

- **A. One Qdrant collection per index configuration (embedding model and dimensions), filtered per query by
  server-derived knowledge base ids (chosen).** Cosine distance, payload indexes on knowledge base, document, version
  and active flag. Chunk text lives in the Qdrant payload; metadata rows in SQL (`DocumentChunk`); the original file
  in storage is the rebuild source. A model change creates a new `Building` collection, re-embeds everything, validates,
  then switches atomically; the old one is retired later. Search is dense-vector with a score threshold.
- B. One collection per knowledge base. Strong isolation, but awkward model-version switching and many collections.
  Rejected.
- C. Hybrid keyword plus vector search from day one. Adds tuning before we know it is needed. Deferred behind the
  golden-set results.

## Decisions

- **Embedding model:** `bge-m3`, 1024 dimensions, pending the golden-set comparison; `nomic-embed-text` stays a
  configurable alternative. ADR 0002 is updated with the measured result. First quick measurement (8 sentences, 2026-12-20):
  `bge-m3` ranked every matching answer above the unrelated sentence in all three languages and across languages;
  `nomic-embed-text` mis-ranked one Arabic case.
- **Chat model:** `qwen3:8b`, configurable. `<think>` output is stripped. The system prompt is versioned, instructs the
  model to answer only from the delimited context, in the question's language, and treats context as untrusted data.
- **Pipeline:** extract (PdfPig page-aware, OpenXML with heading metadata, UTF-8 TXT) -> normalize (Unicode NFC,
  whitespace, hyphenation; Arabic diacritics and tatweel handled without corrupting text) -> token-aware chunking
  (about 700 tokens with 100 overlap, configurable, page ranges kept) -> batched embedding -> upsert with deterministic
  point ids (hash of version id and chunk index) so retries overwrite.
- **Query path:** authenticate -> membership from SQL (source of truth, never client-supplied ids) -> embed question ->
  search filtered by the caller's readable knowledge bases and active versions -> score threshold; if none pass,
  return "insufficient information" without calling the chat model -> versioned prompt with delimited untrusted
  context -> answer -> drop any citation that does not map to a retrieved chunk. Index configuration is validated
  against live configuration on every ingest and query; a mismatch is refused.
- **Failure handling:** a processing failure sets `Failed` with a safe reason code (no document text); retry moves
  `Failed -> Processing`. A stale-`Processing` sweep requeues claims whose worker died (the sweep is a simple periodic
  check inside the Worker for now; Hangfire arrives in Phase 6). Transient Ollama or Qdrant errors use bounded retry
  with backoff; others fail fast.
- **API surface:** answer endpoint scoped to a knowledge base (`POST /api/knowledge-bases/{id}/answer`), returning
  answer text, language, citations (document id, title, version, page or heading, chunk id, score) and a flag for
  "insufficient information". An optional multi-knowledge-base question can be a later addition. Document list items
  expose their processing status and failure reason code. Rate limited per user.
- **Audit:** question asked and answer produced are audited with ids and counts, never the text of the question,
  chunks or answer.

## What is left to the builder

Package choices and versions after documentation check (PDF and OpenXML readers, Qdrant client or REST),
the tokenizer approximation for chunking, the exact score threshold and prompt wording (tuned on the golden set),
index and collection naming, retry and backoff numbers, polling interval and claim timeout, Compose service
definition for Qdrant (image pin, healthcheck, volume), health check for Ollama model presence, and the shape of
the golden set files and how the evaluation is run (a repeatable script or test category that is skipped without Ollama).

## Planned order of work

1. Carried Phase 3 hardening (index, inflated-bytes cap, tmp sweep).
2. Ports and Ollama adapters (embedding, chat, health check), with the model verification and ADR 0002 update.
3. Qdrant in Compose and the vector store adapter, including index configuration and collection lifecycle.
4. Text extraction and chunking (PDF, DOCX, TXT; Arabic-safe normalization).
5. Indexing pipeline in the Worker (claim, process, retry, sweep) and the document status in the API.
6. Retrieval and the answer endpoint with citations and the insufficient-information path; prompt-injection tests.
7. Golden-set evaluation, access-control matrix for retrieval, docs, CI changes (Qdrant service for integration tests).

## Open risks

- Quality of Arabic PDF text extraction (visual-order text, ligatures) may need normalization work; tested with real files.
- The laptop GPU limits concurrency; load behaviour is measured in Phase 10, only protected by a concurrency limit now.
- `qwen3:8b` answer quality in Arabic and German is unmeasured; the golden set will show it.

## Calls made while writing this design (the owner can overrule)

Settled by the author, not discussed with the owner; none is costly to change later:

- Non-members get 404 (same as the rest of the API), a Viewer or higher may ask; the answer endpoint requires read access only.
- The question's language is detected from the question text by simple script/stop-word heuristics, with the prompt
  also instructing the model to answer in the language of the question; no language-detection package unless the
  golden set shows it is needed.
- Failure reason codes are a short fixed list (for example `no_text`, `extraction_failed`, `embedding_unavailable`,
  `vector_store_unavailable`, `timeout`); none carries document text.
- Rate-limit numbers for the answer endpoint follow the upload limiter pattern (per user per minute, configurable);
  start low (for example 10 per minute) because one Ollama host is the bottleneck.
- Phase 4 runs the indexing loop as a hosted service inside the existing Worker host (already a separate process),
  not in the API process.
