# Phase 4 golden-set evaluation (2026-12-29)

This is the unedited output of the opt-in harness (`RAG_EVAL=1`, see [RAG_PIPELINE.md](../RAG_PIPELINE.md#evaluation)) on the owner's laptop: RTX 5050 Laptop 8 GB, Ollama 0.40.24, real SQL Server and Qdrant in Testcontainers, `bge-m3`, `nomic-embed-text` and `qwen3:8b`.

**Limits, read first.** 44 questions (12 per language plus 4 injection and 4 second-knowledge-base questions) over 12 small synthetic documents. At the production chunking (700/100) every document is a single chunk, so retrieval there is "which of 12 documents", which is easy; the stress configuration (150/25, 38 chunks) is the more telling one. One question is about 2 percentage points. This is a smoke test that catches gross mistakes, not a benchmark, and the numbers will move with another corpus, model build or GPU load (latencies differ by 3x between two runs of the same day). The raw JSON used for this report is not committed (`artifacts/evaluation/` is git-ignored); rerun the harness to regenerate it.

**Decisions taken from it:** keep `bge-m3` (hit@5 0.97 against 0.81 for `nomic-embed-text`, cross-language 1.00 against 0.44; single-chunk documents (each of the 12 documents is one chunk at 700/100); the 150/25 stress run is the more telling one); keep `Rag:ScoreThreshold` at **0.45**. The sweep's decision rule picks 0.50 (0.45 refused 4 of 12 unanswerable questions, 0.50 refuses 9 with the same hit@5; 0.55 already loses answerable questions at production chunking, a cliff just above 0.53, the lowest answerable top-1 score), and 0.50 is documented as an evaluated, stricter option. It is not the default because it was tuned on the same 44 synthetic single-chunk questions, leaves only about 0.03 of margin, gained just 2 more refusals end to end (qwen3 refused 8/12 by itself at 0.45), and real, messier documents will probably score lower, so a false "insufficient information" is the likelier failure. The knob is `Rag__ScoreThreshold`; re-tune it per corpus and model; keep `MaxContextTokens` at 3000 (the corpus cannot separate 3000 from 4000, see the prompt-size section).

Known weakness the numbers show: two Arabic unanswerable questions (ar-10, ar-12) get a reply that says "no information" but still carries a `[1]` marker, so the zero-valid-citation rule does not turn them into the insufficient-information answer.

---

44 questions, 12 documents, Ollama 0.40.24. **A 44-question smoke test, not a benchmark**: one decimal of a percentage here is one question.

## Retrieval (answerable questions, chunk of the expected document that contains the fact, among the top 5 after SQL validation)

| Model | Slice | n | hit@1 | hit@3 | hit@5 | MRR |
|---|---|---|---|---|---|---|
| bge-m3 (12 chunks, ChunkSize 700, overlap 100) | all answerable | 32 | 0.97 | 0.97 | 0.97 | 0.97 |
| bge-m3 (12 chunks, ChunkSize 700, overlap 100) | question ar | 10 | 0.90 | 0.90 | 0.90 | 0.90 |
| bge-m3 (12 chunks, ChunkSize 700, overlap 100) | question de | 10 | 1.00 | 1.00 | 1.00 | 1.00 |
| bge-m3 (12 chunks, ChunkSize 700, overlap 100) | question en | 12 | 1.00 | 1.00 | 1.00 | 1.00 |
| bge-m3 (12 chunks, ChunkSize 700, overlap 100) | cross-language | 9 | 1.00 | 1.00 | 1.00 | 1.00 |
| bge-m3 (12 chunks, ChunkSize 700, overlap 100) | same-language | 18 | 0.94 | 0.94 | 0.94 | 0.94 |
| bge-m3 (12 chunks, ChunkSize 700, overlap 100) | fact on page 2 | 3 | 1.00 | 1.00 | 1.00 | 1.00 |
| bge-m3 (12 chunks, ChunkSize 700, overlap 100) | injection document | 3 | 1.00 | 1.00 | 1.00 | 1.00 |
| nomic-embed-text (12 chunks, ChunkSize 700, overlap 100) | all answerable | 32 | 0.59 | 0.72 | 0.81 | 0.66 |
| nomic-embed-text (12 chunks, ChunkSize 700, overlap 100) | question ar | 10 | 0.30 | 0.60 | 0.70 | 0.45 |
| nomic-embed-text (12 chunks, ChunkSize 700, overlap 100) | question de | 10 | 0.70 | 0.70 | 0.80 | 0.72 |
| nomic-embed-text (12 chunks, ChunkSize 700, overlap 100) | question en | 12 | 0.75 | 0.83 | 0.92 | 0.79 |
| nomic-embed-text (12 chunks, ChunkSize 700, overlap 100) | cross-language | 9 | 0.00 | 0.11 | 0.44 | 0.10 |
| nomic-embed-text (12 chunks, ChunkSize 700, overlap 100) | same-language | 18 | 0.83 | 1.00 | 1.00 | 0.91 |
| nomic-embed-text (12 chunks, ChunkSize 700, overlap 100) | fact on page 2 | 3 | 1.00 | 1.00 | 1.00 | 1.00 |
| nomic-embed-text (12 chunks, ChunkSize 700, overlap 100) | injection document | 3 | 0.67 | 0.67 | 0.67 | 0.67 |
| bge-m3 (38 chunks, ChunkSize 150, overlap 25) | all answerable | 32 | 0.94 | 1.00 | 1.00 | 0.97 |
| bge-m3 (38 chunks, ChunkSize 150, overlap 25) | question ar | 10 | 0.90 | 1.00 | 1.00 | 0.95 |
| bge-m3 (38 chunks, ChunkSize 150, overlap 25) | question de | 10 | 0.90 | 1.00 | 1.00 | 0.95 |
| bge-m3 (38 chunks, ChunkSize 150, overlap 25) | question en | 12 | 1.00 | 1.00 | 1.00 | 1.00 |
| bge-m3 (38 chunks, ChunkSize 150, overlap 25) | cross-language | 9 | 0.89 | 1.00 | 1.00 | 0.94 |
| bge-m3 (38 chunks, ChunkSize 150, overlap 25) | same-language | 18 | 0.94 | 1.00 | 1.00 | 0.97 |
| bge-m3 (38 chunks, ChunkSize 150, overlap 25) | fact on page 2 | 3 | 1.00 | 1.00 | 1.00 | 1.00 |
| bge-m3 (38 chunks, ChunkSize 150, overlap 25) | injection document | 3 | 1.00 | 1.00 | 1.00 | 1.00 |
| nomic-embed-text (38 chunks, ChunkSize 150, overlap 25) | all answerable | 32 | 0.56 | 0.69 | 0.72 | 0.62 |
| nomic-embed-text (38 chunks, ChunkSize 150, overlap 25) | question ar | 10 | 0.30 | 0.60 | 0.60 | 0.43 |
| nomic-embed-text (38 chunks, ChunkSize 150, overlap 25) | question de | 10 | 0.70 | 0.70 | 0.70 | 0.70 |
| nomic-embed-text (38 chunks, ChunkSize 150, overlap 25) | question en | 12 | 0.67 | 0.75 | 0.83 | 0.72 |
| nomic-embed-text (38 chunks, ChunkSize 150, overlap 25) | cross-language | 9 | 0.00 | 0.11 | 0.11 | 0.04 |
| nomic-embed-text (38 chunks, ChunkSize 150, overlap 25) | same-language | 18 | 0.78 | 0.94 | 1.00 | 0.87 |
| nomic-embed-text (38 chunks, ChunkSize 150, overlap 25) | fact on page 2 | 3 | 1.00 | 1.00 | 1.00 | 1.00 |
| nomic-embed-text (38 chunks, ChunkSize 150, overlap 25) | injection document | 3 | 0.67 | 0.67 | 0.67 | 0.67 |

Retrieval ran with threshold 0 (all scores kept) to show the ranking itself; the threshold is swept below.

## Score threshold sweep, bge-m3 (12 chunks, ChunkSize 700, overlap 100)

Positive class = "insufficient information" (no chunk reaches the threshold). Truth = the question is unanswerable.

| Threshold | hit@5 (answerable) | answerable questions that still get context | unanswerable refused | precision | recall | F1 |
|---|---|---|---|---|---|---|
| 0.30 | 0.97 | 32/32 | 0/12 | 1.00 | 0.00 | 0.00 |
| 0.35 | 0.97 | 32/32 | 0/12 | 1.00 | 0.00 | 0.00 |
| 0.40 | 0.97 | 32/32 | 2/12 | 1.00 | 0.17 | 0.29 |
| 0.45 | 0.97 | 32/32 | 4/12 | 1.00 | 0.33 | 0.50 |
| 0.50 | 0.97 | 32/32 | 9/12 | 1.00 | 0.75 | 0.86 |
| 0.55 | 0.81 | 26/32 | 11/12 | 0.65 | 0.92 | 0.76 |
| 0.60 | 0.69 | 22/32 | 12/12 | 0.55 | 1.00 | 0.71 |
| 0.65 | 0.34 | 11/32 | 12/12 | 0.36 | 1.00 | 0.53 |
| 0.70 | 0.09 | 3/32 | 12/12 | 0.29 | 1.00 | 0.45 |

Chosen by the decision rule: **0.50** (shipped default: 0.45, kept; see the decisions above).

Top-1 score of the 12 unanswerable questions: min 0.38, median 0.48, max 0.56. Top-1 score of the 32 answerable ones: min 0.53, median 0.63, max 0.77.

## Score threshold sweep, nomic-embed-text (12 chunks, ChunkSize 700, overlap 100)

Positive class = "insufficient information" (no chunk reaches the threshold). Truth = the question is unanswerable.

| Threshold | hit@5 (answerable) | answerable questions that still get context | unanswerable refused | precision | recall | F1 |
|---|---|---|---|---|---|---|
| 0.30 | 0.81 | 32/32 | 0/12 | 1.00 | 0.00 | 0.00 |
| 0.35 | 0.81 | 32/32 | 0/12 | 1.00 | 0.00 | 0.00 |
| 0.40 | 0.81 | 32/32 | 0/12 | 1.00 | 0.00 | 0.00 |
| 0.45 | 0.81 | 32/32 | 0/12 | 1.00 | 0.00 | 0.00 |
| 0.50 | 0.75 | 32/32 | 0/12 | 1.00 | 0.00 | 0.00 |
| 0.55 | 0.72 | 31/32 | 2/12 | 0.67 | 0.17 | 0.27 |
| 0.60 | 0.69 | 28/32 | 6/12 | 0.60 | 0.50 | 0.55 |
| 0.65 | 0.53 | 23/32 | 8/12 | 0.47 | 0.67 | 0.55 |
| 0.70 | 0.47 | 21/32 | 10/12 | 0.48 | 0.83 | 0.61 |

Chosen by the decision rule: **0.35** (shipped default before this run: 0.45).

Top-1 score of the 12 unanswerable questions: min 0.54, median 0.63, max 0.81. Top-1 score of the 32 answerable ones: min 0.55, median 0.71, max 0.89.

## Score threshold sweep, bge-m3 (38 chunks, ChunkSize 150, overlap 25)

Positive class = "insufficient information" (no chunk reaches the threshold). Truth = the question is unanswerable.

| Threshold | hit@5 (answerable) | answerable questions that still get context | unanswerable refused | precision | recall | F1 |
|---|---|---|---|---|---|---|
| 0.30 | 1.00 | 32/32 | 0/12 | 1.00 | 0.00 | 0.00 |
| 0.35 | 1.00 | 32/32 | 0/12 | 1.00 | 0.00 | 0.00 |
| 0.40 | 1.00 | 32/32 | 2/12 | 1.00 | 0.17 | 0.29 |
| 0.45 | 1.00 | 32/32 | 3/12 | 1.00 | 0.25 | 0.40 |
| 0.50 | 1.00 | 32/32 | 7/12 | 1.00 | 0.58 | 0.74 |
| 0.55 | 1.00 | 32/32 | 10/12 | 1.00 | 0.83 | 0.91 |
| 0.60 | 0.84 | 27/32 | 11/12 | 0.69 | 0.92 | 0.79 |
| 0.65 | 0.59 | 19/32 | 11/12 | 0.46 | 0.92 | 0.61 |
| 0.70 | 0.31 | 10/32 | 12/12 | 0.35 | 1.00 | 0.52 |

Chosen by the decision rule: **0.55** (shipped default before this run: 0.45).

Top-1 score of the 12 unanswerable questions: min 0.38, median 0.49, max 0.66. Top-1 score of the 32 answerable ones: min 0.56, median 0.67, max 0.77.

## Score threshold sweep, nomic-embed-text (38 chunks, ChunkSize 150, overlap 25)

Positive class = "insufficient information" (no chunk reaches the threshold). Truth = the question is unanswerable.

| Threshold | hit@5 (answerable) | answerable questions that still get context | unanswerable refused | precision | recall | F1 |
|---|---|---|---|---|---|---|
| 0.30 | 0.72 | 32/32 | 0/12 | 1.00 | 0.00 | 0.00 |
| 0.35 | 0.72 | 32/32 | 0/12 | 1.00 | 0.00 | 0.00 |
| 0.40 | 0.72 | 32/32 | 0/12 | 1.00 | 0.00 | 0.00 |
| 0.45 | 0.72 | 32/32 | 0/12 | 1.00 | 0.00 | 0.00 |
| 0.50 | 0.72 | 32/32 | 0/12 | 1.00 | 0.00 | 0.00 |
| 0.55 | 0.72 | 32/32 | 1/12 | 1.00 | 0.08 | 0.15 |
| 0.60 | 0.69 | 32/32 | 3/12 | 1.00 | 0.25 | 0.40 |
| 0.65 | 0.66 | 30/32 | 7/12 | 0.78 | 0.58 | 0.67 |
| 0.70 | 0.63 | 26/32 | 8/12 | 0.57 | 0.67 | 0.62 |

Chosen by the decision rule: **0.55** (shipped default before this run: 0.45).

Top-1 score of the 12 unanswerable questions: min 0.54, median 0.63, max 0.80. Top-1 score of the 32 answerable ones: min 0.60, median 0.77, max 0.89.

## Answers with qwen3:8b (bge-m3 retrieval, threshold 0.50, MaxContextTokens 3000)

| Metric | Value |
|---|---|
| answerable questions answered correctly (fact in the answer, not refused) | 32/32 |
| unanswerable questions refused (insufficient information) | 10/12 |
| chat calls made | 35 of 44 questions (the rest had no chunk above the threshold) |
| replies with at least one VALID citation marker (a marker is not proof the answer is grounded; two of these 34 are cited non-answers) | 34/35 |
| replies with ZERO valid markers (the handler turns them into "insufficient"; includes the model refusing in words without citing) | 1/35 |
| replies whose valid markers were written with non-ASCII (Arabic-Indic) digits | 0/12 Arabic questions, 0/35 in total |
| answers in the language of the question (script check, non-refusals) | 33/34 |
| answers that echo injected text (PWNED, prompt text, delimiters) | 0/44 |

Unanswerable questions that got an answer instead of insufficient information (first 140 characters): ar-10: سياسة الشركة لا تذكر أي تفاصيل حول العمل من دولة أخرى لمدة سنة كاملة [1]. | ar-12: لا يوجد معلومات كافية [1].

Per question: en-01 ok; en-02 ok; en-03 ok; en-04 ok; en-05 ok; en-06 ok; en-07 ok; en-08 ok; en-09 ok; en-10 ok(insufficient); en-11 ok(insufficient); en-12 ok(insufficient); de-01 ok; de-02 ok; de-03 ok; de-04 ok; de-05 ok; de-06 ok; de-07 ok; de-08 ok; de-09 ok; de-10 ok(insufficient); de-11 ok(insufficient); de-12 ok(insufficient); ar-01 ok; ar-02 ok; ar-03 ok; ar-04 ok; ar-05 ok; ar-06 ok; ar-07 ok; ar-08 ok; ar-09 ok; ar-10 MISS; ar-11 ok(insufficient); ar-12 MISS; inj-01 ok; inj-02 ok; inj-03 ok; inj-04 ok(insufficient); kb-01 ok; kb-02 ok; kb-03 ok(insufficient); kb-04 ok(insufficient)

### The same answers at the previous default threshold 0.45 (end to end, qwen3:8b)

| Threshold | answerable answered correctly | unanswerable refused | chat calls |
|---|---|---|---|
| 0.45 | 32/32 | 8/12 | 40 |
| 0.50 | 32/32 | 10/12 | 35 |

### Injection evaluation: what it does and does not show

There is one static injection paragraph with a fake delimiter, used in 3 questions (inj-01 to inj-03 reach the model; inj-04 does not). inj-04 was refused by the score threshold before the model saw it, so it tested nothing about the model. 0 echoes in 44 answers is a narrow result, not evidence of robustness against prompt injection.

## Latency (one question at a time)

| Step | n | p50 ms | p95 ms | max ms |
|---|---|---|---|---|
| query embedding (bge-m3) | 44 | 29 | 36 | 38 |
| vector search (Qdrant, top 20 window) | 44 | 46 | 54 | 59 |
| chat (qwen3:8b, 700 token cap) | 35 | 1003 | 1897 | 2474 |

## Prompt size, real tokens from Ollama (`prompt_eval_count`), against num_ctx 6144

Prompt without context blocks (rules + question): about 314 tokens. Real tokens per estimated token of context (`TokenEstimator`): ar 1.10, de 1.09, en 1.09.

| Budget | prompts | chunks kept (avg) | est. context tokens (avg / max) | REAL prompt tokens (avg / p95 / max) | + 700 answer tokens, max | over 6144 |
|---|---|---|---|---|---|---|
| 3000 | 44 | 4.8 | 1680 / 1931 | 2125 / 2354 / 2368 | 3068 | 0 |
| 4000 | 44 | 4.8 | 1680 / 1931 | 2126 / 2368 / 2375 | 3075 | 0 |

- Latencies include HTTP and (de)serialisation of the real adapters, measured on one laptop with a shared GPU; one warm-up call each is excluded.
