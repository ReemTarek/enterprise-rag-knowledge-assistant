# AI provider (Ollama)

Decision record: [ADR 0002](ARCHITECTURE_DECISIONS/0002-ollama-provider.md). The application talks to `IChatCompletionService` and `IEmbeddingService`; the only adapter is plain `HttpClient` over Ollama's HTTP API.

## Setup

1. Install Ollama on the host (not in Compose; it needs the GPU) and start it (`http://localhost:11434`).
2. `ollama pull bge-m3` (embeddings, 1024 dimensions, MIT) and `ollama pull qwen3:8b` (chat). `nomic-embed-text` is only needed to rerun the comparison.
3. API and Worker read `Ai__Ollama__BaseUrl`. Host-run default `http://localhost:11434`; the Compose services use `http://host.docker.internal:11434` (the API and Worker are attached to the `egress` network for this; see the egress trade-off in SECURITY.md). If Ollama listens only on 127.0.0.1 and the container cannot reach it, set `OLLAMA_HOST=0.0.0.0` for the Ollama process, and understand that this exposes it to the LAN: use a host firewall rule.
4. Check: `GET /api/admin/dependencies` (admin token) reports Ollama and Qdrant. It never affects `/health/ready`.

## Models and settings

| Setting | Default | Why |
|---|---|---|
| `Ai:Ollama:EmbeddingModel` / `EmbeddingDimensions` | `bge-m3` / 1024 | multilingual (ar/de/en, also across languages) |
| `Ai:Ollama:ChatModel` | `qwen3:8b` | sent with `think:false`; any `<think>` block is still stripped |
| `NumCtx` | 6144 | largest value that kept both models resident on 8 GB; 8192 made them evict each other (ADR 0002) |
| `KeepAlive` | 30m | sent on every call; a different value reloads the model |
| `TimeoutSeconds` | 180 | chat |
| `QueryTimeoutSeconds` / `QueryMaxRetries` | 30 / 1 | interactive question embedding fails fast |
| `MaxConcurrentChats` / `QueueWaitSeconds` | 2 / 60 | a full queue returns 503 with `Retry-After: 5` |
| `EmbeddingBatchSize` | 16 | ingestion |
| `QueryPrefix` / `DocumentPrefix` | empty | `nomic-embed-text` needs `search_query: ` / `search_document: ` |

Worst case for one answer: 60 s queue + 2 x 30 s query embedding + 180 s chat = 300 s (the chat call is never retried, `maxAttempts` 1, so one 180 s attempt is the most it can add; embeddings: 2 attempts of 30 s); nginx `/api/` allows 330 s (a test enforces the relation). Ollama 4xx answers and malformed responses become a 503 problem with `ai_request_rejected` / `ai_response_invalid`, never an echo of the message.

## VRAM and latency (RTX 5050 Laptop, 8 GB, Ollama 0.40.24)

Residency table and cold/warm figures: ADR 0002. At `num_ctx` 6144 both models stay resident (about 6.5 GB used, 1.7 GB free). Golden-set run of 2026-12-29 (warm models, one call at a time, one laptop, shared GPU): query embedding p50 29 ms / p95 36 ms; Qdrant search p50 46 ms / p95 54 ms; chat p50 1.0 s / p95 1.9 s (earlier run the same day: p50 3.0 s / p95 5.2 s, so treat chat latency as "1 to 5 s warm"). Cold loads: first embed about 5 s, first chat about 15-17 s.

Real prompt sizes (Ollama `prompt_eval_count`): about 314 tokens of rules plus the question, 1.09-1.10 real tokens per estimated token of context; with `MaxContextTokens` 3000 the largest prompt was 2368 tokens (+ 700 answer cap = 3068, far below 6144).

## Model comparison on the golden set

`bge-m3` hit@5 0.97 versus `nomic-embed-text` 0.81 (cross-language 1.00 versus 0.44); single-chunk documents (each of the 12 documents is one chunk at 700/100); the 150/25 stress run is the more telling one. Kept `bge-m3`. Changing the embedding model triggers an automatic rebuild into a new Qdrant collection with downtime for answers (RAG_PIPELINE.md). Full tables: [evaluation results](evaluation/2026-12-phase4-results.md).

## Not measured

Other GPUs, `OLLAMA_MAX_LOADED_MODELS`, concurrent chats from several users (the queue limits it to 2), models other than the three above.
