# ADR 0002: Ollama as AI provider

Status: Accepted (2026-12-20); final golden-set numbers added 2026-12-29 (Phase 4 Task 10).

## Context
The system needs local, cost-free chat completion and embeddings during development, behind provider-neutral ports.
Documents and questions are Arabic, English and German, so the original `nomic-embed-text` default (English-centric) had to be replaced or justified.

## Decision
Use Ollama running natively on the host (`http://localhost:11434`; `host.docker.internal:11434` from containers), behind `IChatCompletionService` and `IEmbeddingService` (adapters over plain `HttpClient`, no client package).
- **Embedding model: `bge-m3`**, 1024 dimensions, cosine. Licence MIT (`ollama show bge-m3 --license` prints the MIT text; 566.7 M parameters, 8192-token context, F16). `nomic-embed-text` (768 dims, 2048-token context) stays a configurable alternative via `QueryPrefix`/`DocumentPrefix`.
- **Chat model: `qwen3:8b`**, requested with `think:false`, `num_ctx` 6144 (the largest value measured to keep both models resident on an 8 GB GPU, see below) and `keep_alive` 30m on every call; any `<think>` block is still stripped from the reply.
- Model names and dimensions come only from configuration (`Ai:Ollama:*`), never from code.

## Measurements (this machine, 2026-12-20)
Figures marked "(Task 2 session)" below were measured earlier today in one session and were not re-measured (models were already resident); they are single observations, not averages. Hardware: NVIDIA GeForce RTX 5050 Laptop GPU, 8151 MiB VRAM; Ollama 0.40.24, default settings (no `OLLAMA_MAX_LOADED_MODELS` set); both models 100% GPU.

| Measure | Result |
| --- | --- |
| Availability | `bge-m3:latest` (1.2 GB on disk), `qwen3:8b` (5.2 GB), `nomic-embed-text` (274 MB) pulled and served |
| Dimension | `/api/embed` returns 1024 floats per input (asserted by `Bge_M3_Returns1024Dimensions`) |
| bge-m3 cold start (Task 2 session) | first embed 7.7 s total, of which model load 5.2 s |
| bge-m3 warm latency (Task 2 session; the controlled run above and the re-check give 0.03-0.10 s) | one short query 17-53 ms (5 runs: 53, 26, 23, 26, 17); a batch of 16 passages of about 370 words each 662 ms |
| bge-m3 VRAM (Task 2 session) | 724 MiB used on the GPU (`ollama ps`: 664 MB, context 4096) from a 0 MiB baseline |
| qwen3:8b VRAM | `ollama ps` SIZE by `num_ctx`: 4096 5.58 GB, 6144 5.88 GB, 8192 6.2 GB (earlier single measurements: 8192 6032 MiB used, 4096 5452 MiB used) |
| qwen3:8b latency (Task 2 session; the controlled run gives cold about 15-17 s, warm 0.4-0.7 s for "say pong" in the re-check) | cold chat 14.2 s (load 13.0 s); warm "say pong" 166 ms |

**Residency depends on the chat `num_ctx`, not on the two models as such.** Controlled experiment, one run per `num_ctx` value (no repeats, so no variance is known) (owner's RTX 5050 Laptop 8 GB, Ollama 0.40.24, 2026-12-20; same `num_ctx` on every call; call order embed, chat, embed, chat, embed; bge-m3 0.66 GB, qwen3:8b 5.58 GB at 4096 and 5.88 GB at 6144):

| Chat `num_ctx` | Residency | Warm calls | Cold first calls |
| --- | --- | --- | --- |
| 4096 | both models stay resident | 0.04-0.10 s each | embed about 5 s, chat about 15-17 s |
| 6144 | both models stay resident | 0.04-0.10 s each | embed about 5 s, chat about 15-17 s |
| 8192 | they evict each other on every call | 11-15 s each | (every call is a cold load) |

The earlier observation that both models were resident together at `num_ctx` 4096 was correct; the eviction appears with 8192 (the likely cause, not separately verified, is the larger KV cache not fitting next to bge-m3 in 8 GB). The first Task 2 note that the models "do not stay resident together" is superseded by this table. Re-check with the adapters' own request bodies after the change (embed without options, chat `num_ctx` 6144, `keep_alive` 30m, both models already loaded; 2026-12-20, `ollama ps` afterwards: bge-m3 664 MB ctx 4096 and qwen3:8b 5.9 GB ctx 6144, both 100% GPU, 6465 MiB of 8151 MiB used): embed 1.74 s, then chat 0.43 s, embed 0.069 s, chat 0.66 s, embed 0.040 s, chat 0.41 s, embed 0.034 s. Margin at 6144: 8151 - 6465 = 1686 MiB VRAM free. Consequences: set `Ai:Ollama:NumCtx` to 6144 or less on an 8 GB GPU (default 6144; larger values are allowed but log a warning when the options are first resolved, not at host startup); every chat call must send the same `num_ctx` and `keep_alive`, because a different value reloads the model; `keep_alive` is sent from configuration (default 30m) on embed and chat. Cold loads remain: the first embed after idle about 5 s and the first chat about 15-17 s, which the 180 s chat timeout and the bounded queue absorb. Query embeddings use their own 30 s timeout and at most one retry so an interactive question fails fast. Not measured: `OLLAMA_MAX_LOADED_MODELS` (would restart the owner's Ollama); numbers for GPUs other than this one.

### Multilingual sanity check
Set (reconstructed; the original 2026-12-20 eight-sentence set was not stored): one fact ("employees get 30 days of paid annual leave") in English, Arabic and German, one unrelated topic (a cake recipe) in the same three languages, and one question per language. Criterion: for each question, the lowest cosine over the three translations of the fact must beat the highest cosine over the three unrelated sentences (same-language and cross-language). The same check runs as the test `Bge_M3_RanksTranslationAboveUnrelated_ForArabicEnglishGerman`.

| Model | EN question margin | AR question margin | DE question margin | Result |
| --- | --- | --- | --- | --- |
| `bge-m3` | +0.319 | +0.334 | +0.305 | all three pass (related min 0.67-0.70, unrelated max 0.36-0.37) |
| `nomic-embed-text` (with `search_query:`/`search_document:`) | -0.044 | -0.332 | -0.145 | all three mis-ranked cross-language |
| `nomic-embed-text` (no prefixes) | -0.040 | -0.425 | -0.144 | all three mis-ranked cross-language |

This is a small, strict check (it includes cross-language matches); it is a sanity result, not a quality benchmark. The golden-set comparison below replaces it.

### Golden-set comparison (2026-12-29)

44 questions in ar/de/en over 12 synthetic documents (a smoke test, not a benchmark; full tables in [the results](../evaluation/2026-12-phase4-results.md)). Production chunking, answerable questions (n = 32), hit: `bge-m3` 0.97 (single-chunk documents (each of the 12 documents is one chunk at 700/100); the 150/25 stress run is the more telling one; ar 0.90, de 1.00, en 1.00, cross-language 1.00, MRR 0.97) against `nomic-embed-text` 0.81 (ar 0.70, cross-language 0.44, MRR 0.66). `bge-m3` stays. With 150-token chunks (38 chunks) `bge-m3` reaches hit 1.00 and `nomic-embed-text` 0.72. The score threshold sweep favoured 0.50 over the initial 0.45 (refuses 9 of 12 unanswerable questions instead of 4, hit unchanged; 0.55 begins to lose answerable questions), but the default **stays 0.45**: 0.50 was tuned on the same 44 synthetic questions, sits only about 0.03 below the lowest answerable top-1 score (0.53), gained only 2 more end-to-end refusals of 12, and real documents will probably score lower, so a false "insufficient information" is the likelier failure. 0.50 is a documented stricter option (`Rag__ScoreThreshold`), to be re-tuned per corpus and model. `qwen3:8b` with `num_ctx` 6144 answered all 32 answerable questions and refused 10 of 12 unanswerable ones; real prompts were at most 2.4 k tokens.

## Consequences
- Changing the embedding model or its dimension changes the vector space, so it requires a new Qdrant collection (one collection per model and dimension), re-embedding all chunks and a switch-over; a collection never holds two models.
- `nomic-embed-text` needs task prefixes (`search_query: `, `search_document: `); `bge-m3` needs none, so the prefixes default to empty.
- Quality and latency depend on local hardware; with one 8 GB GPU the chat `num_ctx` must stay at 6144 or below for both models to remain resident (see above).
- Failure behaviour: transient Ollama failures are retried 3 times (200 ms x 2^n); a missing model (HTTP 404) or an unreachable host is a `DependencyUnavailableException`, and `OllamaHealthCheck` (tag `dependencies`, not `ready`) reports it without affecting `/health/ready`.
- The ports allow another provider later.
