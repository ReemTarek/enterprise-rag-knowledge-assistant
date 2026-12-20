# ADR 0002: Ollama as AI provider

Status: Accepted (2026-12-20). Final retrieval numbers from the golden set are added in Phase 4 Task 10.

## Context
The system needs local, cost-free chat completion and embeddings during development, behind provider-neutral ports.
Documents and questions are Arabic, English and German, so the original `nomic-embed-text` default (English-centric) had to be replaced or justified.

## Decision
Use Ollama running natively on the host (`http://localhost:11434`; `host.docker.internal:11434` from containers), behind `IChatCompletionService` and `IEmbeddingService` (adapters over plain `HttpClient`, no client package).
- **Embedding model: `bge-m3`**, 1024 dimensions, cosine. Licence MIT (`ollama show bge-m3 --license` prints the MIT text; 566.7 M parameters, 8192-token context, F16). `nomic-embed-text` (768 dims, 2048-token context) stays a configurable alternative via `QueryPrefix`/`DocumentPrefix`.
- **Chat model: `qwen3:8b`**, requested with `think:false` and `num_ctx` 8192; any `<think>` block is still stripped from the reply.
- Model names and dimensions come only from configuration (`Ai:Ollama:*`), never from code.

## Measurements (this machine, 2026-12-20)
Hardware: NVIDIA GeForce RTX 5050 Laptop GPU, 8151 MiB VRAM; Ollama 0.40.24, default settings (no `OLLAMA_MAX_LOADED_MODELS` set); both models 100% GPU.

| Measure | Result |
| --- | --- |
| Availability | `bge-m3:latest` (1.2 GB on disk), `qwen3:8b` (5.2 GB), `nomic-embed-text` (274 MB) pulled and served |
| Dimension | `/api/embed` returns 1024 floats per input (asserted by `Bge_M3_Returns1024Dimensions`) |
| bge-m3 cold start | first embed 7.7 s total, of which model load 5.2 s |
| bge-m3 warm latency | one short query 17-53 ms (5 runs: 53, 26, 23, 26, 17); a batch of 16 passages of about 370 words each 662 ms |
| bge-m3 VRAM | 724 MiB used on the GPU (`ollama ps`: 664 MB, context 4096) from a 0 MiB baseline |
| qwen3:8b VRAM | `num_ctx` 8192: 6.2 GB in `ollama ps`, 6032 MiB used; `num_ctx` 4096: 5.6 GB, 5452 MiB |
| qwen3:8b latency | cold chat 14.2 s (load 13.0 s); warm "say pong" 166 ms |

**The two models do not stay resident together on this 8 GB GPU.** Loading `qwen3:8b` (even at `num_ctx` 4096) unloaded `bge-m3`, and the next embed unloaded `qwen3:8b`: every swap cost a full model load (bge-m3 10.5 s, qwen3 12.7-13.9 s). The earlier estimate that both fit (0.66 GB + 5.58 GB) holds on paper but Ollama's scheduler did not keep both loaded here. Consequences: ingestion (embeds only) is unaffected; an answer request that follows a chat call pays about 10 s for the query embedding and about 13 s for the next chat load; the chat adapter's 180 s timeout and the bounded queue absorb this, but the answer endpoint latency budget (Task 9) must account for it. Setting `OLLAMA_MAX_LOADED_MODELS=2` was not tried (it would restart the user's Ollama service) and may not help if the scheduler is memory-driven.

### Multilingual sanity check
Set (reconstructed; the original 2026-12-20 eight-sentence set was not stored): one fact ("employees get 30 days of paid annual leave") in English, Arabic and German, one unrelated topic (a cake recipe) in the same three languages, and one question per language. Criterion: for each question, the lowest cosine over the three translations of the fact must beat the highest cosine over the three unrelated sentences (same-language and cross-language). The same check runs as the test `Bge_M3_RanksTranslationAboveUnrelated_ForArabicEnglishGerman`.

| Model | EN question margin | AR question margin | DE question margin | Result |
| --- | --- | --- | --- | --- |
| `bge-m3` | +0.319 | +0.334 | +0.305 | all three pass (related min 0.67-0.70, unrelated max 0.36-0.37) |
| `nomic-embed-text` (with `search_query:`/`search_document:`) | -0.044 | -0.332 | -0.145 | all three mis-ranked cross-language |
| `nomic-embed-text` (no prefixes) | -0.040 | -0.425 | -0.144 | all three mis-ranked cross-language |

This is a small, strict check (it includes cross-language matches); it is a sanity result, not a quality benchmark. The golden-set comparison (Task 10) replaces it.

## Consequences
- Changing the embedding model or its dimension changes the vector space, so it requires a new Qdrant collection (one collection per model and dimension), re-embedding all chunks and a switch-over; a collection never holds two models.
- `nomic-embed-text` needs task prefixes (`search_query: `, `search_document: `); `bge-m3` needs none, so the prefixes default to empty.
- Quality and latency depend on local hardware; with one 8 GB GPU, embedding and chat models swap in and out (see above).
- Failure behaviour: transient Ollama failures are retried 3 times (200 ms x 2^n); a missing model (HTTP 404) or an unreachable host is a `DependencyUnavailableException`, and `OllamaHealthCheck` (tag `dependencies`, not `ready`) reports it without affecting `/health/ready`.
- The ports allow another provider later.
