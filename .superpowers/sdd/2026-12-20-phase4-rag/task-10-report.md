# Task 10 report (Phase 4, last task)

Branch `phase-4-rag`. Commits: `88ef460` (Part A, Task 9 follow-ups), `c9337f2` (golden set, harness, access matrix, threshold 0.50, CI), `6ddc955` (docs), plus a final docs commit (deploy check). CI on `6ddc955`: run 52490334965, all four jobs success (backend 4m23s, frontend 1m22s, container-smoke 2m59s, e2e success).

## Part A (all seven items done, except the optional Retry-After)
1 nginx `/api/` timeouts 330 s (API worst case 300 s), test `scripts/nginx-config.test.mjs` (red first). 2 `ToString()` redaction for AnswerRequest/AnswerDto/CitationDto/AnswerQuestionCommand; AnswerSecurityTests now force every Serilog override to Verbose; removing the redaction made 6 tests fail with a real Trace leak (ControllerActionInvoker). 3 anonymous `/health/dependencies` removed, `GET /api/admin/dependencies` (admin 200, member 403, anonymous 401); docs corrected. 4 egress trade-off documented. 5 429-before-401 wording. 6 `ai_request_rejected` / `ai_response_invalid` map to 503 (red first: 2 failures). 7 probe cache test with manual clock (mutation "no cache": 2 tests fail), rate limiter window configurable (`RateLimit:WindowSeconds`), deterministic tests. Not done: optional Retry-After on index_mismatch (the exception cannot tell rebuild from permanent mismatch).

## Part B
- Golden set: 44 questions (12 each en/de/ar incl. 3 unanswerable each, cross-language, second page; 4 injection; 4 second-KB), 12 synthetic documents committed as TXT/DOCX/PDF with sources and generator. Always-on `GoldenCorpusTests` (6) prove every evidence string is in the extracted text on the expected page and that the Arabic PDF extracts dotted letters.
- Harness: `RAG_EVAL=1`, 8 eval tests, skip cleanly without Ollama or models (verified by default runs: 8 skipped + 1 generator skipped).
- Access matrix on real SQL + real Qdrant: 9 tests. Mutations: dropping the IndexedVersionId check fails 1 (dual-active), disabling `accessible` fails 4, `OnlyActive:false` fails 1; **survivor**: removing the `document.IsDeleted` check (redundant with the EF soft-delete filter).
- Results (docs/evaluation/2026-12-phase4-results.md): bge-m3 hit@5 0.97 (ar 0.90, de 1.00, en 1.00, cross-language 1.00), MRR 0.97 vs nomic-embed-text 0.81 (cross-language 0.44). Threshold 0.50 (refuses 9/12 unanswerable, hit@5 unchanged; 0.45 refused 4/12); default changed 0.45 -> 0.50 (RagOptions, both appsettings, OptionsValidationTests). qwen3:8b at 0.50: 32/32 answerable correct, 10/12 unanswerable refused, 34/35 replies with a valid citation, 0 Arabic-digit markers, 0 injection echoes, language 33/34. Latency p50/p95: embed 29/36 ms, search 46/54 ms, chat 1003/1897 ms (an earlier run of the same day: 2955/5157). Prompt tokens max 2368 (+700) vs num_ctx 6144; 3000 vs 4000 not decidable on this corpus (budget never binds), 3000 kept.
- CI: images pre-pulled (3 retries), `-m:1`; `vectordb` was already in the smoke log loop. Backend job 3m40s -> 4m23s (Test step 3:00 -> 3:34: sequential projects plus 15 new tests; flakiness did not recur in CI).
- Docs: RAG_PIPELINE.md, AI_PROVIDER.md, evaluation results, ADR 0002, README, ARCHITECTURE, DATABASE_DESIGN, DOMAIN_MODEL, INFRASTRUCTURE, PROJECT_PROGRESS, IMPLEMENTATION_ROADMAP.

## Tests (local, Release)
Domain 102, Application 550, Architecture 40, Infrastructure 428 passed + 10 skipped (8 evaluation + generator + 1 earlier), API integration 425, frontend Vitest 358, node scripts all pass. 0 build warnings. One run of `SqlIngestionQueueTests.Claim_EightConcurrentClaimersOverThreeVersions...` failed with a SQL connection error while two full test runs competed for the machine; it passed on rerun and in CI (pre-existing test, not investigated further).

## Deployed stack check (throwaway project `erag-verify`, port 18080, own images/volumes, torn down; owner's project untouched)
Worked: upload via proxy, Worker indexed 3 docs in about 6 s with real Ollama, cited English and Arabic answers, insufficient answer for an off-topic question, admin dependency route 401/200 with Ollama and Qdrant Healthy, anonymous `/health/dependencies` 404, deletion hides the document at once and the reconcile pass removed its vector (3 -> 2 points about 10 min later; no purge-grace wait needed).

## Deviations
Corpus committed as binaries (plan: generated at test time); Almarai instead of Noto for Arabic PDFs (PdfPig loses dotted letters of Noto); admin-only route replaces anonymous `/health/dependencies`; `RateLimit:WindowSeconds` added; extra stress chunking (150/25) and a second chat pass at 0.45; combined SQL+Qdrant fixture; optional Retry-After and a `NO_ANSWER` sentinel not implemented.

## Unverified
Model-change rebuild and a second Worker in the deployed stack; other GPUs; real-world documents (scans, long tables); the 0.50 margin (0.03) on other corpora; the cited Arabic non-answers (known limitation).
