# Phase 5 Design: Conversations, Streaming Answers and the Chat Screen

Status: draft for approval, 2027-01-01. Builds on the approved master design
(`2026-11-18-enterprise-rag-design.md`, sections 5, 7, 11b) and the merged Phase 4
(`2026-12-20-phase4-rag-design.md`, `docs/RAG_PIPELINE.md`). This document records what Phase 5 delivers and the
decisions made for it; it does not repeat those documents.

## Intent and why

Phase 4 lets a program ask one question of a knowledge base and get one cited answer
(`POST /api/knowledge-bases/{id}/answer`). No person can use that yet: there is no screen, no history, and the
answer arrives all at once after a wait that is 1 to 3 seconds when the models are warm and about 15 seconds when
they are cold. Phase 5 is the first time a member of the organization can sit down, open a knowledge base, ask
questions, watch the answer appear, and open the sources it cites. Conversations are saved so the member can come
back to them. The defining requirement carries over from Phase 4: no chunk, answer, citation or title may reach a
user who is not entitled to it, and that now includes the saved history.

## Goals

- A member (any role, including Viewer) of a knowledge base can create conversations in it, send questions, and
  see the answer stream in token by token, followed by validated citations.
- Conversations and messages persist. Only the person who started a conversation can read it. Removing someone
  from a knowledge base hides their conversations about it immediately; citations are re-checked against current
  access whenever history is read.
- A sent question can be stopped while it streams; the model call is cancelled server-side.
- A "Chat" tab in the knowledge base page with a conversation list and a thread, in Arabic, English and German,
  right-to-left correct, keyboard and screen-reader usable.
- The two Arabic "no information" replies that still carried a citation in the Phase 4 evaluation are fixed with a
  language-independent sentinel (`NO_ANSWER`, prompt `answer-v2`).
- Conversations can be renamed and deleted. Deleting removes the messages and their source rows.
- Evidence: API tests through the real pipeline, an authorization matrix for every new route, log-capture tests,
  browser tests (streaming, stop, error, access, RTL, axe), and one manual end-to-end check on the deployed stack
  with the real Ollama.

## Non-goals

- **No conversation memory.** Each question is answered on its own; the saved history is a display log, not model
  input. Follow-up questions such as "and contractors?" are not understood as follow-ups. The UI says so once, in
  plain words. Rewriting follow-ups into standalone questions (option B below) is the documented next step, not part
  of this phase.
- No sharing or export of conversations, no search across conversations, no attachments, no message editing, no
  "regenerate", no thumbs up/down feedback.
- No Markdown or HTML rendering of answers: answers are shown as plain text with line breaks preserved.
- No notifications (SignalR, push) and no RabbitMQ: Phases 6 and 8. No Redis: Phase 7.
- No tuning of `Rag__ScoreThreshold` on real documents: there are none yet, and the value stays at 0.45.
- No change to how documents are indexed, retrieved or re-validated.

## Anti-goals (failure even if it "works")

- A person reads another person's conversation, including an administrator who is not the author.
- A removed member can still read their old answers about that knowledge base, or a citation reveals the title of a
  document they can no longer see.
- A question, an answer, a chunk, a document title or a conversation title appears in a log line, an audit entry,
  a problem response or a prompt where it does not belong.
- Stored history becomes a way to smuggle instructions into later prompts. (Avoided by design: history is never
  put into a prompt in this phase.)
- The screen shows a citation marker as a link that the server later strips, or presents a half-streamed answer as
  final.
- A stopped or failed stream leaves the screen spinning forever or the GPU slot occupied.

## Constraints

- Angular 22 zoneless, Material, Transloco ar/en/de, strict CSP (no inline script or style the production build
  cannot hash), Vitest and Playwright as today. The UI follows the patterns of the Documents tab.
- One Ollama host: chat stays behind the existing 2-slot concurrency limit and the existing per-user answer rate
  limit (default 10 a minute). Streaming does not raise either.
- SSE (server-sent events) is the master design's choice for chat tokens. The browser `EventSource` cannot send a
  POST body or an `Authorization` header, so the client reads the stream with `fetch`.
- nginx already has `proxy_buffering off` and a 330 s timeout on `/api/`. SSE responses must not be compressed or
  cached.
- The existing access rules hold: non-members and missing knowledge bases get the same 404; the membership check
  runs before body validation; `IAccessPolicy` decides access inside the handler.
- No document, question or answer text in logs, audit entries or problem bodies; DTOs that carry text redact it
  in `ToString()`.
- No new third-party package unless licence, advisories and .NET 11 / Angular 22 support are checked first.

## Approaches considered

### Conversation memory

- **A. No memory (chosen).** The model sees only the current question plus retrieved chunks. Simple, keeps the
  measured retrieval path unchanged, and means stored history can never inject instructions into a prompt.
  Cost: follow-up questions do not work as follow-ups.
- **B. Rewrite follow-ups into standalone questions.** One extra model call per message; works well in general but
  is unmeasured for Arabic and German on this hardware, and needs its own evaluation. Next step after Phase 5.
- **C. Put the last few turns in the prompt.** Cheap to build, but spends the 6144-token context on history, lets
  old text steer retrieval, and reopens stored-injection risk.

### Streaming

- **A. The send-message request is itself the SSE stream (chosen).** One POST returns `text/event-stream`. The
  server saves the messages, so a dropped connection still leaves a record, and stopping the stream cancels the
  model call.
- **B. No streaming yet.** The simplest, but a cold start leaves about 15 seconds of blank screen.
- **C. Conversation API first, UI later.** Splits one feature across two merges, and the ask box is the point.

### Where the chat lives

- **A. A "Chat" tab inside the knowledge base page (chosen),** beside Documents. It matches how Documents was
  built and a conversation already belongs to exactly one knowledge base.
- **B. A top-level chat page.** Needs a knowledge base picker and breaks the one-conversation-one-knowledge-base
  model.

## Decisions

**Data model** (new migration; SQL only, no chunk text):
- `Conversation`: Id, KnowledgeBaseId, OwnerUserId, Title (max 120), CreatedAt, UpdatedAt. Hard delete (removing a
  conversation removes its messages and sources); soft delete is not used because a deleted conversation should
  not linger.
- `ChatMessage`: Id, ConversationId, Role (User | Assistant), Content, Language (`ar` | `de` | `en`), Status
  (`Complete` | `Cancelled` | `Failed`), InsufficientInformation, PromptVersion, FailureCode (stable code or null),
  CreatedAt. A user message is always `Complete`. **A `Cancelled` or `Failed` assistant message stores no text**
  (`Content` empty): partial model output is uncited and unvalidated, and Phase 4 deliberately discards such text.
  The client keeps what it received in memory until the page is reloaded; history shows "stopped" or "failed".
  The fixed insufficient-information reply is stored as text in the question's language (history must not change if
  a language pack changes later).
- `MessageSource` (only sources that survived citation validation are stored): MessageId (FK to `ChatMessage`,
  cascade), Marker, DocumentId, VersionId, ChunkIndex, PageStart, PageEnd, Score. **No foreign keys to `Documents`
  or `DocumentVersions`** (plain ids), so the existing purge is never blocked and citations are never silently
  cascade-deleted. No title and no heading are stored: the title comes from SQL at read time (a rename shows
  immediately) and the heading from the live `DocumentChunk` row for (VersionId, ChunkIndex) if it still exists.
  Pages are numbers, not content, and are kept.
- Limits: at most 100 conversations per user per knowledge base and 200 messages per conversation; exceeding them
  is a 409 with a stable code. A question is at most the existing 2000 characters. **One stream at a time per
  conversation** (a second send gets 409 `conversation_busy`) and at most 2 streams per user at once (the two GPU
  slots; beyond that 429 `too_many_streams`), enforced in process (the API is a single process in this
  deployment, the same assumption Phase 4 makes for the Worker). The 100-conversation cap is checked at create
  time, serialised per (user, knowledge base) by a SQL Server application lock held in a transaction, so parallel
  creates cannot exceed it.
- Conversation titles are user content (derived from the first question): never logged, never in audit entries;
  purged with the conversation.

**Access.** A conversation is visible to its owner only. Not other members, not the knowledge base Owner, not
administrators. Every route checks membership of the knowledge base through `IAccessPolicy` first, then ownership.
The two 404 bodies are deliberately different and consistent with Phase 4: a non-member, a removed member, an admin
who is not a member, and a soft-deleted or missing knowledge base get "Knowledge base not found." for **any**
conversation id (their own old one and an unknown one alike, so a removed member cannot tell whether their old rows
still exist); a member gets "Conversation not found." for a conversation that is missing, someone else's, or in
another knowledge base (handlers filter on both `KnowledgeBaseId` and `OwnerUserId`). The order (policy before the
row lookup) is part of the contract and pinned by tests. A former member gets 404 for the
whole conversation list and every conversation; the rows are kept and become readable again only if the person is
re-added. A soft-deleted knowledge base is 404 for everyone. **Retention:** the existing purge job already removes the
documents of knowledge bases soft-deleted past the grace window (60 minutes by default) but never deletes the
knowledge base row itself. Phase 5 extends that job: conversations (and their messages and sources) of such a
knowledge base are hard-deleted at the same time, and `MessageSource` rows of a purged document are deleted with it
(the messages stay). Until then the conversations are unreachable but their question text is still in SQL; this is
the same not-an-erasure-guarantee statement the docs already make for deleted documents.

**Routes** (all under `/api/knowledge-bases/{knowledgeBaseId}/conversations`, all authenticated, any member role):
- `GET` list (mine, newest first, paged), `POST` create (`{ }`; the title starts empty and is set from the first
  question).
- `GET /{id}`, `PATCH /{id}` rename, `DELETE /{id}`.
- `GET /{id}/messages` (oldest first, paged). Citations are rebuilt on read from SQL only (no Qdrant query): a source
  is `available: true` when the document is live and the version still exists; it then carries the current title,
  pages, and the heading if its chunk row still exists, plus `olderVersion: true` when the cited version is no longer
  the document's indexed one (the answer came from text that has since been replaced; the link opens that version
  through the existing download path and its access checks). Otherwise it is `available: false` with no title, no
  heading and no pages.
- `POST /{id}/messages` with `{ "question": "..." }` streams the answer (below).
- The Phase 4 route `POST /api/knowledge-bases/{id}/answer` stays as the stateless API for programs and shares the
  same answering core, so both get `answer-v2`.

**Stream protocol** for `POST .../messages` (`Content-Type: text/event-stream`, `Cache-Control: no-store`,
`X-Accel-Buffering: no`, no compression, a comment line every 15 s as a heartbeat):
1. **Order of steps.** Authentication, rate limit, access (404), question validation (400), limits (409, 429),
   retrieval, and acquiring the chat slot all happen **before** any response header is sent and before anything is
   written to SQL. A failure in any of them is a normal problem response (404, 400, 409, 429, or 503 for busy,
   index mismatch and dependency outage), and nothing is persisted: no orphan question, no title, no message
   count. Only after the slot is held does the handler save the user message (setting the title from the first
   question) and send the stream headers. A failure after that point, including the chat call failing before
   its first token, is an `error` event; the user message stays and the assistant message is saved as `Failed`.
   (This needs the chat adapter to expose "acquire the slot" separately from "stream".)
2. `event: sources`, data: the retrieved sources for this question (marker, documentId, title, version, pages,
   heading). The client shows them as "looking at these documents" but does not link them yet.
3. `event: token`, data: `{ "text": "..." }`, repeated.
4. `event: done`, data: the saved assistant message with citations validated against what was retrieved (markers
   the model invented are stripped, and `[1,2]`-style markers are rewritten, exactly as in Phase 4). **The `done`
   text is authoritative**: the client replaces the streamed text with it, and the screen reader announces it.
   If no valid citation survives, or the model answered `NO_ANSWER`, the message is the fixed
   insufficient-information text with `insufficientInformation: true`, no citations, and the saved message holds
   that text.
5. `event: error`, data: `{ "code": "..." }` (stable codes only), then the stream closes. The assistant message is
   saved as `Failed`.
- When nothing passes the score threshold the model is not called: the stream sends `sources` (empty) and `done`
  at once.
- **Hold-back for the sentinel.** The server buffers the first characters of the model output (enough to tell
  whether it starts with `NO_ANSWER`) before sending any `token` event. If it does, no token events are sent at all
  and the result is the insufficient path.
- **Markers while streaming.** `[n]` markers appear as plain text in token events. The client turns them into
  links only when `done` arrives, because until then the server may still strip one.
- **Persistence timing.** The user message is saved once the slot is held (step 1 above). The assistant message is
  saved once at the end: `Complete`, or `Cancelled` / `Failed` with empty text and no sources. A process crash
  mid-stream leaves a question without an answer; the user simply asks again.
- **Cancellation.** A client disconnect or a Stop click cancels the token passed to the chat adapter and the
  vector store; the Ollama request is aborted and the slot is released. The final save and the audit entry use a
  separate short-lived token (a few seconds), not the request's, so a disconnect still records the `Cancelled`
  message.
- **Timeouts.** The existing 180 s chat budget becomes a total deadline for the stream, counted from slot
  acquisition, plus a 60 s idle timeout between chunks. A stalled or over-long stream releases the slot and ends
  with `error` code `timeout`. The worst-case sum behind the 330 s nginx timeout does not change, so that pinned test
  stays valid; the heartbeat comment keeps proxies from closing a quiet stream early.
- **Access during a stream.** The access token is not re-validated while the stream runs (bounded by the timeouts,
  about 5 minutes at most). Membership and user-active state are re-checked once right before the assistant
  message is saved and `done` is sent; if access was lost the message is not saved and the stream ends with
  `error` code `forbidden`.
- **Rate limit.** A send counts against the same per-user `answer` policy (10 a minute in total) as the stateless
  route; the UI and programs using `/answer` share that budget.
- The chat adapter gains a streaming call (`IChatCompletionService` returns an async sequence of text pieces; the
  existing non-streaming call stays for the stateless route). `<think>` handling keeps working on a stream
  (`think:false` is already sent; a stray block is still stripped before any token event).

**Titles.** The title is the first question cut at a word boundary to about 60 characters. No model call for
titles. The owner can rename.

**Client.**
- A `Chat` tab beside `Documents` in the knowledge base page: on wide screens a conversation list on one side and
  the thread on the other; on phones the list and the thread are two views.
- Composer: multi-line field, Enter sends, Shift+Enter makes a new line, a Stop button replaces Send while
  streaming, the field keeps the text if sending fails before the stream starts.
- The thread renders each message as plain text in a container with `dir="auto"` so Arabic and Latin text align
  correctly, with the citation list under the answer (title, page or heading). Opening a source uses the
  existing document download path and the existing access checks.
- The stream is read with `fetch` and the access token; a 401 before the stream starts triggers the normal
  refresh-and-retry once.
- Accessibility: the message list is a `role="log"` region; it is not updated token by token (that would be read out
  character by character); the finished answer is announced once on `done`, with `aria-busy` set while streaming.
  Stop, Send, rename and delete are reachable by keyboard; contrast is checked in both directions with axe.
- New strings in ar, en and de; the drift and i18n guards stay green.
- A single line under the composer says each question is answered on its own.

**Tests.**
- API integration tests run the real pipeline with a fake chat service and cover: full stream, sentinel, zero
  valid citations, cancel, failure, limits, every route's authorization matrix (owner, other member, KB owner,
  admin non-member, removed member, soft-deleted KB, unauthenticated), re-authorization of citations on read, and
  log/audit capture with a unique marker string at the most detailed log level.
- A real-SQL-and-Qdrant retrieval test stays in the existing matrix and gains "a removed member's history".
- Playwright uses mocked stream responses to test the screen (streaming render, Stop, error, insufficient,
  history, RTL, axe, keyboard) because CI has no Ollama. One opt-in full-stack check with the real Ollama is run
  manually (below).
- Sentinel compliance of qwen3 is measured with the existing opt-in harness and the result is recorded honestly.

## What is left to the builder

Exact DTO and type names and the SQL indexes; paging parameters; the size of the sentinel hold-back buffer; how
often the client redraws while tokens arrive; the layout details of the tab; the wording of the new strings
(reviewed by a native speaker later, as for the existing ones).

## Planned order of work

1. `answer-v2` and the `NO_ANSWER` sentinel in the stateless path, a streaming-capable chat adapter and answering
   core, harness re-run to measure compliance.
2. Domain, migration and Application handlers for conversations and messages (list, create, rename, delete,
   history with re-authorization, limits), with the access matrix.
3. The streaming send-message handler: persistence timing, cancellation, hold-back, error codes.
4. API: controllers, the SSE result, rate limit, problem mappings, nginx/compose checks, log-capture and
   authorization tests.
5. Frontend: models, API client with the `fetch` stream reader, Chat tab, list, thread, composer, citations,
   strings, RTL.
6. Browser tests, axe, docs (API_DESIGN, FRONTEND, SECURITY, DATABASE_DESIGN, RAG_PIPELINE, README), and one
   manual end-to-end check on the deployed stack with the real Ollama in a throwaway Compose project.

Each task is built by one agent and reviewed by a fresh one, as in Phases 2 to 4.

## Open risks

- **Sentinel compliance is unmeasured.** qwen3 ignored "do not cite" in 2 of 12 unanswerable cases; it may also
  ignore "reply exactly NO_ANSWER". The zero-valid-citation rule stays as fallback; the harness result decides
  whether the sentinel is worth keeping.
- **SSE through the deployed proxy** is only proven by the manual check with real Ollama; CI cannot exercise it.
- **Access changes mid-stream.** A stream is not re-authorized while it runs (about 5 minutes at most); only the
  final save is re-checked (see Decisions). A removed member may therefore receive the rest of an answer that
  started while they still had access. Accepted.
- **Conversation limits are enforced in one process.** Running two API instances would need a shared lock;
  that is out of scope until the deployment changes.
- **Partial Arabic text** can reorder visually while tokens arrive in mixed-direction answers. `dir="auto"` per
  message helps; it may still flicker. Measured in the browser tests, not solved in advance.
- **Single GPU slot pair.** Two concurrent streams are all the hardware serves; a third user gets a busy 503
  before the stream starts. That is the existing behavior, now visible in a UI.
- **No memory is a visible product limit.** The UI says so; users will still try follow-ups.

## Calls made while writing this design (the owner can overrule)

- Conversations are hard-deleted, not soft-deleted; those of a soft-deleted knowledge base are hard-deleted by the
  purge job after the existing grace window.
- Only the author can read a conversation, including against Owners and administrators.
- A cancelled or failed answer stores no text (only the fact and a code); the partial text lives in the browser
  until reload.
- Nothing is persisted when a send fails before the stream starts (busy, outage, limits).
- `MessageSource` has no foreign keys to documents or versions and stores no title or heading; a source that cites an
  older version is labelled as such.
- One stream per conversation and two per user at once; a second send gets 409 or 429.
- Sends share the existing `answer` rate-limit budget.
- The 180 s chat budget is the total stream deadline, with a 60 s idle timeout.
- Membership is re-checked once before saving the assistant message.
- Titles come from the first question and are not generated by the model.
- Limits of 100 conversations per user per knowledge base and 200 messages per conversation.
- Answers are shown as plain text; no Markdown.
- The screen reader hears the finished answer once instead of every token.
- Playwright tests use mocked streams because CI has no Ollama; the real-Ollama check is manual and opt-in.
- The stateless `POST .../answer` route stays and shares the core.
- Re-tuning the score threshold on real documents is not part of this phase.
