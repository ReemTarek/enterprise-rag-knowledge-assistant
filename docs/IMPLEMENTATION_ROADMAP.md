# Implementation Roadmap

Source: spec section 10. Each phase gets its own plan with tasks, tests and definition of done.

1. Foundation
2. Identity & KBs
3. Documents
4. RAG & Ollama (in-process ingestion)
5. Conversations & SSE streaming
6. RabbitMQ / MassTransit / outbox / Hangfire
7. Redis
8. Notifications (SignalR, Web Push)
9. PWA
10. Security & quality
11. Docker / CI/CD hardening (basic CI starts in Phase 1)
12. Deployment readiness (cost estimate; no cloud spend without approval)

Dependencies are sequential except 7/8/9, which can reorder after 6.

## Phase 4 final state (2026-12-29)

Phase 4 (RAG and Ollama, in-process ingestion in the Worker) is implemented on `phase-4-rag`, not merged: extraction, chunking, `bge-m3` embeddings, Qdrant with SQL as authority, rebuild/reconcile/purge, retrieval with SQL re-validation, injection-aware prompt, cited answers behind `POST /api/knowledge-bases/{id}/answer`, admin dependency health, golden-set evaluation and docs ([RAG_PIPELINE.md](RAG_PIPELINE.md), [AI_PROVIDER.md](AI_PROVIDER.md), [results](evaluation/2026-12-phase4-results.md)). Deliberately not done: any ask/chat UI (Phase 5, together with conversations and SSE streaming), manual retry API, OCR, multi-Worker scaling. Next phase: 5.
