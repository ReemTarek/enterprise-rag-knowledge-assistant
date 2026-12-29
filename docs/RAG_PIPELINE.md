# RAG pipeline

How a file becomes searchable and how a question becomes a cited answer. Status: implemented in Phase 4 (backend and API only; there is **no chat UI until Phase 5**, ask through `curl`, see the README). Numbers in this file come from [the golden-set evaluation](evaluation/2026-12-phase4-results.md), a 44-question smoke test, not a benchmark.

## Flow

```
upload (API)  ->  SQL: Document + DocumentVersion (Uploaded), file on disk
                         |   queue = SQL rows, claimed by the Worker
                         v
Worker: claim -> extract text (PdfPig / OpenXml / UTF-8) -> chunk (700 / 100 estimated tokens)
        -> embed (Ollama, batches of 16) -> upsert vectors to Qdrant (point id = chunk id)
        -> SQL: chunks saved, version Indexed, IndexedVersionId set on the document

question (API, Viewer and above) -> authorise (404 for non-members) -> embed question (30 s, 1 retry)
        -> Qdrant search filtered by knowledge base and the Active collection, over-fetch x4
        -> SQL re-validation of EVERY hit -> context budget (3000 estimated tokens)
        -> prompt answer-v1 (random delimiter, document text treated as data) -> qwen3:8b
        -> sanitise [n] markers -> answer + citations, or "insufficient information"
```

SQL is the authority. Qdrant is a derived index: a hit counts only if the document is live, its `IndexedVersionId` equals the hit's version, and that version is `Indexed` in SQL. Soft-deleted knowledge bases and documents, replaced versions, removed members and Retired collections therefore never reach a prompt, even if their vectors are still in Qdrant (covered by the access matrix tests on a real SQL Server and a real Qdrant: `RetrievalAccessMatrixTests`).

## Version states

`Uploaded` (waiting) -> `Processing` (claimed by a Worker, heartbeat) -> `Indexed` or `Failed`. A failed version keeps a stable `FailureReason` code, never a message and never document text.

| Failure code | Meaning |
|---|---|
| `no_text` | extraction succeeded but there was no text (scanned PDF without OCR) |
| `extraction_failed` | corrupt or unsupported file, limits exceeded (`MaxPages`, `MaxExtractedBytes`) |
| `embedding_unavailable` | Ollama unreachable, model missing or request rejected (`ai_request_rejected`, `ai_response_invalid` when seen from the API) |
| `vector_store_unavailable` | Qdrant unreachable |
| `timeout` | extraction or embedding exceeded its time limit |
| `worker_lost` | the claim expired (`ClaimTimeoutMinutes`) and attempts ran out |
| `index_mismatch` | the live embedding settings differ from the Active index; a rebuild is needed |
| `database_unavailable`, `processing_error`, `duplicate_content` | self-describing; the last is a same-bytes upload in the same knowledge base |

Transient failures are retried up to `Ingestion:MaxAttempts` (3) with `RetryBackoffSeconds` between attempts. Warning (not failure): `arabic_pdf_low_quality`, set when an Arabic PDF extracts with the signature of lost dotted letters.

There is **no manual retry API**: a failed document is replaced by uploading a new version, or deleted.

## Tuning knobs

| Setting | Default | Notes |
|---|---|---|
| `Rag:ChunkSize` / `ChunkOverlap` | 700 / 100 | estimated tokens (`TokenEstimator`), real tokens are about 1.09-1.10 per estimate |
| `Rag:TopK` | 5 | chunks sent to the model at most |
| `Rag:ScoreThreshold` | **0.50** | cosine; changed from 0.45 by the evaluation (below). Re-measure after changing models or chunking |
| `Rag:MaxContextTokens` | 3000 | estimated tokens of context; with the 314-token prompt overhead and a 700-token answer cap the worst case stays far under `num_ctx` 6144 |
| `Rag:MaxAnswerTokens` | 700 | sent as `num_predict` |
| `Rag:MaxQuestionChars` | 2000 | longer questions get a 400 problem |
| `Rag:OverfetchMultiplier` / `MaxCandidates` | 4 / 50 | hits fetched per request so SQL re-validation can drop some |
| `Ai:Ollama:*` | see [AI_PROVIDER.md](AI_PROVIDER.md) | models, timeouts, queue |
| `Ingestion:*` | see INFRASTRUCTURE.md | poll interval, claim timeout, limits, reconcile interval |
| `Storage:PurgeGraceMinutes` / `PurgeIntervalMinutes` | 60 / 10 | deleted documents and abandoned uploads are purged after the grace period |
| `RateLimit:AnswerPermitsPerMinute` / `WindowSeconds` | 10 / 60 | per user |

## Answer rules

- No chunk above the threshold: "insufficient information" and **no chat call** (saves the GPU).
- The model must cite with `[n]`. Markers are sanitised: Arabic-Indic, Persian and fullwidth digits are mapped to ASCII, unknown numbers are dropped. A reply with **zero valid markers is turned into "insufficient information"**.
- Known limit: a reply that says "no information" but still contains a valid `[1]` is shown as an answer with a citation (2 of 12 unanswerable questions in the evaluation, both Arabic).
- Retrieved text is untrusted: a random delimiter wraps each chunk and the prompt tells the model to treat it as data. In the evaluation, 0 of 44 replies repeated the injected strings. That is evidence, not a guarantee.
- Logs and audit records carry ids, counts, codes and timings, never question or answer text (the request/response DTOs also redact themselves in `ToString`, so even Trace-level MVC logging does not leak them).

## Operations

- **Rebuild** (automatic): changing the embedding model or dimensions makes the Active collection stale. The Worker builds a new collection from the stored files, validates counts, then switches in one SQL save and deletes the old collection. **While that runs, questions and new ingests get `index_mismatch` (503)**: a documented downtime trade-off, no dual-serving. A lost Qdrant volume is rebuilt the same way.
- **Reconcile** (automatic, every `ReconcileIntervalMinutes`, for documents with activity inside `OrphanWindowHours`): removes or switches off the vectors of versions that must not be queryable (terminally failed, superseded, deleted, soft-deleted documents) and deletes the collection of any retired index configuration that still exists. It never changes SQL state and logs counts only. Retrieval does not depend on it for correctness (SQL re-validation).
- **Purge** (automatic): soft-deleted documents, replaced versions and abandoned uploads are removed after the grace period: Qdrant points first, then SQL rows, then files.
- **Reindex**: replacing a document (new version) indexes the new version and flips `IndexedVersionId` atomically; the old vectors are removed by the reconcile pass. Deleting a document hides it at once (SQL); its vectors are removed by the reconcile pass and the purge after the grace window.
- **Single Worker assumption**: claims are SQL-based and survive a restart, but the rebuild and the reconciler assume one Worker instance. Do not scale the Worker to more than one replica.
- **PdfPig is not sandboxed**: PDF parsing runs in the Worker process with a time limit and size limits, not in an isolated process.

## Evaluation

Opt-in, never part of CI:

```
RAG_EVAL=1 dotnet test tests/EnterpriseRag.Infrastructure.Tests -c Release --filter "Category=Evaluation"
```

Needs Docker (SQL Server and Qdrant Testcontainers) and Ollama on `localhost:11434` with `bge-m3`, `nomic-embed-text` and `qwen3:8b`; it skips with a message otherwise. It runs one Ollama call at a time, takes several minutes (the 2026-12-29 run: about 10), and writes `artifacts/evaluation/golden-*.json|md` (git-ignored). `RAG_EVAL_REPORT_JSON=<file>` regenerates the markdown from a stored JSON. The corpus and 44 questions live in `tests/EnterpriseRag.Infrastructure.Tests/Evaluation/Golden/` (original synthetic text, see its README); the always-on `GoldenCorpusTests` check that every expected fact really is in the extracted text of the committed files.

Decision rule for the threshold: best F1 of the insufficient-information class, provided hit@5 does not fall below its value at the lowest threshold, in the middle of a plateau.

Headline results (bge-m3, production chunking 700/100, 32 answerable questions): hit@5 0.97 (ar 0.90, de 1.00, en 1.00, cross-language 1.00), MRR 0.97; `nomic-embed-text` 0.81 and cross-language 0.44. Threshold 0.50 refuses 9 of 12 unanswerable questions with unchanged hit@5, 0.45 only 4 of 12, 0.55 starts losing answerable questions. With qwen3:8b at 0.50: 32/32 answerable answered with the fact, 10/12 unanswerable refused, 34 of 35 replies with a valid citation, 0 Arabic-digit markers, 0 injection echoes. Real prompts stay under 2.4 k tokens against `num_ctx` 6144. Details and the bad news (narrow margin, two cited Arabic non-answers, one German question answered in Arabic) are in [the results](evaluation/2026-12-phase4-results.md).

## Known limits

- Arabic PDFs from producers that build dotted letters from separate glyphs lose the dots in PdfPig (`arabic_pdf_low_quality` warning); PDFs with ordinary fonts (for example Almarai, used in the test corpus) extract correctly.
- 3000 versus 4000 `MaxContextTokens` could not be decided: with this corpus the budget never binds (largest context 1931 estimated tokens).
- The corpus is small and synthetic; real documents (long tables, scans, mixed layouts) are not measured.
- No OCR, no manual retry, no ask UI before Phase 5.
