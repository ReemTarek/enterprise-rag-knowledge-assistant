# API Design

All JSON, camelCase, enums as strings (`"Admin"`, `"Viewer"`). Enums are accepted **only** as strings: an integer
(`"globalRole": 1`, `"role": 99`) is a 400. All routes except those marked *anonymous* require
`Authorization: Bearer <accessToken>`; missing/invalid/stale tokens get 401.

**Must change password**: while the caller's stored `mustChangePassword` is true, every authenticated route answers
**403** with `type: https://enterprise-rag.local/problems/password-change-required`, except the allowlist
`POST /api/auth/password` and `GET /api/me`. Anonymous routes (login, refresh, logout, health) are unaffected. The
flag is read from the database on every request: after a successful password change the same access token works on
the next request; after an admin reset the user's existing tokens are blocked immediately.

## Error format

RFC 7807 / 9457 `application/problem+json`. Every error body contains `type`, `title`, `status`, `traceId` and
`correlationId` (also returned in the `X-Correlation-Id` response header; a client-supplied value is accepted if it
is 1-64 characters of `[A-Za-z0-9-_.]`). Clients branch on `type`, never on `title`/`detail`. Validation errors add an
`errors` map (field to messages); attempted values are never echoed. 499 has no body.

```json
{
  "type": "https://enterprise-rag.local/problems/not-found",
  "title": "Not found",
  "status": 404,
  "detail": "Knowledge base not found.",
  "traceId": "00-...",
  "correlationId": "..."
}
```

`type` values (prefix `https://enterprise-rag.local/problems/`; other statuses use `http-<status>`):

| type | Status | When |
|---|---|---|
| `validation` | 400 | FluentValidation or model binding (malformed JSON, integer enum, missing required field) |
| `bad-request` | 400 | malformed `If-Match` |
| `business-rule` | 400 | domain rule violation |
| `unauthorized` | 401 | missing/invalid/expired/stale token (with `WWW-Authenticate: Bearer`), wrong credentials, failed refresh |
| `forbidden` | 403 | role too low (non-admin on admin route, member below the required KB role) |
| `password-change-required` | 403 | caller must change their password first (see above) |
| `not-found` | 404 | not found or not visible |
| `conflict` | 409 | duplicate, already a member, last owner, self-deactivation, lost race without `If-Match` |
| `precondition-failed` | 412 | stale `If-Match` |
| `precondition-required` | 428 | `If-Match` missing |
| `file-rejected` | 422 | upload understood but unusable (`code`: `empty`, `corrupt`, `malware`) |
| `payload-too-large` | 413 | upload over the size limit (`code`: `too_large`) |
| `unsupported-media-type` | 415 | upload is not `multipart/form-data`, or its extension/content is not an allowed type (`code`: `unsupported_type`, `content_mismatch`) |
| `too-many-requests` | 429 | rate limit |
| `service-unavailable` | 503 | Ollama, Qdrant or SQL unavailable or too slow (`code`: `embedding_unavailable`, `chat_unavailable`, `vector_store_unavailable`, `timeout`, `database_unavailable`) or the chat queue is full (`code`: `busy`, with `Retry-After: 5`); only the stable `code`, never a host, URL or exception text; also returned by any other endpoint when SQL is down |
| `index-mismatch` | 503 | the vector index was built with another embedding model or dimensions than the configured one, or does not exist yet (`code`: `index_mismatch`) |
| `internal-error` | 500 | unexpected |

| Status | Meaning |
|---|---|
| 400 | Validation failure (`errors` map of field to messages), malformed JSON, malformed `If-Match`, business-rule violation |
| 401 | Missing/invalid/expired token, wrong credentials (always the generic "Invalid credentials.") |
| 403 | Authenticated but not allowed (non-admin on admin route, member below the required KB role), or password change required (distinct `type`) |
| 404 | Not found **or not visible** (non-member, soft-deleted KB: identical body) |
| 409 | Conflict: duplicate email, already a member, last owner, self-deactivation, a concurrent change on an endpoint without `If-Match` (e.g. membership) |
| 413 | Upload larger than 25 MiB (`payload-too-large`, `code: too_large`); any non-upload request body over 1 MiB is refused by the server with 413 as well |
| 415 | Upload not multipart, extension not pdf/docx/txt, or content does not match the extension (`unsupported-media-type`, `code`) |
| 422 | Upload is empty or corrupt (`file-rejected`, `code`) |
| 412 | `If-Match` does not match the knowledge base's current rowversion (also when the body changes nothing), or it changed concurrently |
| 428 | `If-Match` required but absent |
| 429 | Rate limit exceeded (`Retry-After` seconds) |
| 503 | A dependency is down or too slow, the chat queue is full (`Retry-After`), or the index does not match the configured embedding model (`service-unavailable` / `index-mismatch`, `code`) |
| 499 | Client closed the request |
| 500 | Unexpected; generic detail outside Development |

Request-shape errors (400, 428) are evaluated before the resource is resolved.

## Paging

`?page=1&pageSize=20` (page >= 1, pageSize defaults to 20 when < 1, capped at 100). Pages beyond 21474836
(`int.MaxValue / 100`) are clamped to it and return an empty page (200), never an error.
Response: `{ "items": [...], "page": 1, "pageSize": 20, "totalCount": 3 }`.

## Auth (`/api/auth`)

| Method and route | Auth | Request | Response |
|---|---|---|---|
| `POST /api/auth/login` | anonymous, 10/min/IP | `{ email, password }` (password max 128) | 200 `{ accessToken, expiresAtUtc, mustChangePassword }` + `Set-Cookie: refresh_token`, `Cache-Control: no-store`, `Pragma: no-cache`; 401 generic (also for a password over 128 chars); 429 |
| `POST /api/auth/refresh` | anonymous, 30/min/IP | no body; cookie `refresh_token` | 200 as login with a rotated cookie (`no-store`); 401 (missing/unknown/expired/reused) which also deletes a presented cookie; 429 |
| `POST /api/auth/logout` | anonymous, 30/min/IP | no body; cookie | 204 always; cookie cleared |
| `POST /api/auth/password` | Bearer (allowed while a change is required), 10/min/IP shared with login | `{ currentPassword, newPassword }` (both max 128; + refresh cookie to keep the current session) | 204; 400 policy / wrong current password (counts towards lockout; refused while locked out); 429 |

Cookie: `refresh_token`, `HttpOnly; Secure; SameSite=Strict; Path=/api/auth`, expires with the token (7 days).

## Current user

| Method and route | Auth | Response |
|---|---|---|
| `GET /api/me` | Bearer (allowed while a change is required) | 200 `{ id, email, displayName, globalRole, mustChangePassword }` |

## User directory

| Method and route | Auth | Response |
|---|---|---|
| `GET /api/users/directory?query=` | Bearer | 200 `[{ id, displayName, email }]`, active users only, max 20, ordered by name. `query` 2-100 chars (trimmed) else 400. Matches email or display name (case-insensitive substring). |

## Admin users (`/api/admin/users`, role Admin; non-admin 403)

| Method and route | Request | Response |
|---|---|---|
| `POST /api/admin/users` | `{ email, displayName, globalRole }` (`User`/`Admin`; email max 256, name max 200) | 201 `{ id, email, temporaryPassword }`, `Cache-Control: no-store`; 400; 409 duplicate email |
| `GET /api/admin/users?page&pageSize` | - | 200 paged `{ id, email, displayName, globalRole, isActive, mustChangePassword, lockoutEndUtc }` ordered by email |
| `POST /api/admin/users/{id}/deactivate` | - | 204; revokes all sessions; 404 unknown user; 409 deactivating yourself |
| `POST /api/admin/users/{id}/reset-password` | - | 200 `{ temporaryPassword }`, `Cache-Control: no-store`; sets mustChangePassword, lifts lockout, revokes sessions; 404 |

## Knowledge bases (`/api/knowledge-bases`)

`KnowledgeBaseDto`: `{ id, name, description, myRole, createdAt, updatedAt, rowVersion }`. Name 1-200 chars, description
max 2000. Single-KB responses (create, get, update) carry `ETag: "<rowVersion>"` (strong, quoted base64). Membership changes also touch the knowledge-base row, so they change its ETag.

| Method and route | Min role | Request | Response |
|---|---|---|---|
| `POST /api/knowledge-bases` | any user | `{ name, description? }` | 201 + `Location` + `ETag`, caller becomes Owner; 400 |
| `GET /api/knowledge-bases?page&pageSize` | - | - | 200 paged; only KBs the caller is a member of (admins included), ordered by name |
| `GET /api/knowledge-bases/{id}` | Viewer | - | 200 + `ETag`; 404 |
| `PUT /api/knowledge-bases/{id}` | Owner | `{ name, description? }` + header `If-Match: "<rowVersion>"` | 200 + new `ETag`; 428 no If-Match; 400 invalid If-Match (`*`, weak, list, non-base64) or body; 403; 404; 412 stale |
| `DELETE /api/knowledge-bases/{id}` | Owner | - | 204, soft delete (immediately 404 for everyone); 403; 404 |

## Members (`/api/knowledge-bases/{knowledgeBaseId}/members`)

`KnowledgeBaseMemberDto`: `{ userId, displayName, email, role }`; roles `Viewer`, `Editor`, `Owner`.
The caller's role on the KB in the route is checked first (404 non-member, 403 below the required role), then the target user.

| Method and route | Min role | Request | Response |
|---|---|---|---|
| `GET .../members` | Viewer | - | 200 list, ordered by role (Owner first) then name |
| `POST .../members` | Owner | `{ userId, role }` (role required) | 201 member; 400; 404 unknown/inactive user; 409 already a member |
| `PUT .../members/{userId}` | Owner | `{ role }` (required) | 200 member; same role = no-op 200; 404 not a member; 409 demoting the last owner |
| `DELETE .../members/{userId}` | Owner | - | 204; 404 not a member; 409 removing the last owner |

## Documents (`/api/knowledge-bases/{knowledgeBaseId}/documents`)

Roles: **Viewer** lists, reads and downloads; **Editor** and **Owner** also upload, replace, rename and delete. A
non-member always gets 404 (identical body to a missing knowledge base), a member below the required role 403, and a
document, version or knowledge base that does not match the route (another knowledge base, soft-deleted, unknown) the
same 404 as a missing document. The role is checked before the request body is validated or read.

`DocumentDto`: `{ id, knowledgeBaseId, title, currentVersionId, status, currentVersion, versionCount, createdAt, updatedAt,
rowVersion, versions, errorCode, warningCode }`. `status` is the status of the current version (the latest one when none is current); `versions`
(newest first) is only filled by the details route. `VersionDto`: `{ id, versionNumber, originalFileName, contentType, sizeBytes,
sha256, status, errorCode, warningCode, createdAt }`; storage keys are never exposed. Responses carry `ETag: "<rowVersion>"`.
The Worker moves a version Uploaded -> Processing -> Indexed or Failed (`errorCode` is a safe reason such as `no_text`, `extraction_failed`, `embedding_unavailable`, `index_mismatch`). `warningCode` is set on an Indexed version when extraction quality is doubtful (`arabic_pdf_low_quality`). `errorCode`/`warningCode` on `DocumentDto` come from the current (else latest) version. A "failed first upload" (hidden unless `includeFailed`) is a document whose only version is Failed and has no stored content (`sha256` null); a document that failed while processing (e.g. `no_text`) appears in the normal list.

| Method and route | Min role | Request | Response |
|---|---|---|---|
| `POST .../documents` | Editor | `multipart/form-data`: optional `title` field **before** the single `file` part | 201 + `Location` + `ETag` + `DocumentDto`; 400 not a valid request (no `file` part, other part names, malformed body, title over 4 KiB or invalid, title rules); 403; 404; 409 duplicate content in this knowledge base (`existingDocumentId`); 413; 415; 422; 429 |
| `GET .../documents?page&pageSize&status&includeFailed` | Viewer | `status` is a version status name; `includeFailed` (default `false`) includes documents whose only version is `Failed` (the empty entry a rejected first upload leaves) | 200 paged (`items`, `page`, `pageSize`, `totalCount`, `failedCount`), most recently updated first; `totalCount` and paging exclude failed first uploads unless `includeFailed=true`; `failedCount` is how many the knowledge base holds, shown or not; 400 unknown `status`; 404 |
| `GET .../documents/{documentId}` | Viewer | - | 200 + `ETag` with all versions; 404 |
| `POST .../documents/{documentId}/versions` | Editor | same multipart body (`title` is ignored) | 201 + `Location` (the document) + new `ETag` + `DocumentDto`; same errors as the upload; a failed replace leaves the current version unchanged |
| `GET .../documents/{documentId}/versions/{versionId}/content` | Viewer | - | 200 file stream (any finished version, old ones included); 404 unknown, other document/knowledge base, unfinished or failed version, or missing object |
| `PATCH .../documents/{documentId}` | Editor | `{ title }` + header `If-Match: "<rowVersion>"` | 200 + new `ETag`; 428 no If-Match; 400 invalid If-Match or title; 412 stale. Order: authentication, then the role (404 non-member, 403 viewer), then the `If-Match` check (428/400), then the document lookup and 412 |
| `DELETE .../documents/{documentId}` | Editor | - | 204; soft delete (404 immediately), files are purged after the grace window; 403; 404 |

**Upload mechanics.** The body is read as a stream: the `file` part goes through the inspector into storage while the
request is still arriving, so memory use does not depend on the file size. The size cap (`Storage:MaxFileSizeBytes`,
default 25 MiB) is enforced on the bytes actually read, not on `Content-Length`; a larger `Content-Length` (more than the
cap plus 1 MiB for the multipart envelope) is refused up front. The request-size limit is raised only on the two upload
routes (server default: 1 MiB). The client's part `Content-Type` and the file extension are never trusted: the extension must
be `pdf`, `docx` or `txt` and match the detected content, and the stored content type comes from the detection
(`application/pdf`, the Word `...wordprocessingml.document` type, `text/plain; charset=utf-8`). The file name is sanitised
(path parts, control and bidirectional-override characters removed, at most 255 characters) and is display data only; the
`filename*` form (RFC 5987) is preferred over `filename` when both are sent, so Arabic and other non-ASCII names survive.
`title` defaults to the file name without its extension. A first upload that is rejected leaves an empty `Failed` document
entry (visible in the list with status `Failed`; it can be deleted) and never an object in storage. Uploads and replacements
are rate limited per user (default 20 per minute, `RateLimit:UploadPermitsPerMinute`), 429 with `Retry-After`.

**Download headers.** `Content-Disposition: attachment; filename="<ASCII fallback>"; filename*=UTF-8''<percent-encoded>`
(only printable ASCII; quotes, backslashes, semicolons and control characters cannot appear raw, so a file name cannot
inject headers or change the disposition), `X-Content-Type-Options: nosniff`, `Cache-Control: no-store`,
`Content-Security-Policy: default-src 'none'; sandbox`, and the detected `Content-Type` and exact `Content-Length`. The file is
always streamed through the API (no presigned URLs), so authorization applies to every download.

## Answers (`POST /api/knowledge-bases/{knowledgeBaseId}/answer`)

Asks one question of one knowledge base and returns an answer built only from that knowledge base's indexed documents, with
citations. **Viewer** and above (Editor, Owner) may ask; a non-member, an admin who is not a member, a removed member and a
missing or soft-deleted knowledge base all get the same 404 body. The membership check comes from SQL on every request and
runs before the body is validated (so a non-member sending an empty question gets 404, not 400). The client never sends
filters: the knowledge base comes from the route and the chunks are filtered server-side and re-validated against SQL
(document alive, version still the document's indexed version) before they reach the prompt.

Request (`Content-Type: application/json` only, body at most 32 KiB; other media types get 415): `{ "question": "text" }`.
The question is trimmed and must be 1 to 2000 characters (`Rag:MaxQuestionChars`); a violation is a 400 `validation` problem whose
messages never repeat the question.

200 response (`Cache-Control: no-store`):

```json
{
  "answer": "Employees have 25 vacation days per year [1].",
  "language": "en",
  "insufficientInformation": false,
  "citations": [
    { "marker": 1, "documentId": "...", "documentTitle": "Leave policy", "versionId": "...", "versionNumber": 2,
      "pageStart": 3, "pageEnd": 3, "heading": "Vacation", "chunkId": "...", "score": 0.71 }
  ]
}
```

- `language` is the language of the question (`ar`, `de` or `en`; heuristic, French and mixed input fall back to `en`); the answer
  is requested in that language.
- `[n]` in `answer` is `citations[].marker` (markers may be sparse when the model cites a subset). Markers the model invents are
  removed; `[١]` (Arabic-Indic), `[۱]` (Persian) and fullwidth digits are mapped to `[1]`. `documentTitle` and `versionNumber` come
  from SQL at answer time (a rename shows immediately); `pageStart`/`pageEnd` are null for formats without pages.
- **Insufficient information is a 200**, not an error: `insufficientInformation: true`, `citations: []`, `answer` is a fixed text in
  the question's language. It is returned when the knowledge base has nothing indexed, no chunk passes the similarity threshold
  (the chat model is then not called at all), or the model's reply cites nothing valid (the reply text is discarded: an uncited
  statement is not a grounded answer).
- The chat reply is capped (`Rag:MaxAnswerTokens`, default 700).

| Status | `type` | When |
|---|---|---|
| 400 | `validation` | empty, whitespace-only or over-long question, malformed JSON, a non-string `question` |
| 401 | `unauthorized` | no or invalid token |
| 404 | `not-found` | not a member (including admins), unknown or soft-deleted knowledge base |
| 413 | `payload-too-large` | body over 32 KiB |
| 415 | `unsupported-media-type` | not `application/json` |
| 429 | `too-many-requests` | more than `RateLimit:AnswerPermitsPerMinute` (default 10) requests in a minute **per user**; `Retry-After` in seconds. Every request counts, including rejected ones |
| 503 | `service-unavailable` | `code` `embedding_unavailable`, `chat_unavailable`, `vector_store_unavailable`, `timeout`, `database_unavailable`, or `busy` (the chat queue, at most `Ai:Ollama:MaxConcurrentChats` calls at once, stayed full for `QueueWaitSeconds`; `Retry-After: 5`) |
| 503 | `index-mismatch` | the index was built with another embedding model or dimensions (a model change needs the Worker's rebuild; answers are refused meanwhile) |

Neither the question, the answer, chunk text, document titles nor file names are ever written to logs, audit entries or problem
bodies (`rag.question.asked` and `rag.answer.produced` audit entries hold ids, lengths, counts and the language code).

## Operational

| Route | Auth | Response |
|---|---|---|
| `GET /health/live` | anonymous | 200 process is up |
| `GET /health/ready` | anonymous | 200 database reachable, 503 otherwise (names and status only) |
| `GET /api/admin/dependencies` | admin | Ollama (`ollama`) and Qdrant (`qdrant`) reachability: `{ status, totalDurationMs, checks: [{ name, status, code }] }`. Always 200 when the caller is an admin (403 for members, 401 anonymous); the verdict is `status` (`Healthy`/`Degraded`/`Unhealthy`). `code` is one of `ok`, `ollama_unreachable`, `ollama_model_missing`, `vector_store_unavailable`; no host, URL, model name or exception text. Cached 5 s (`Health:DependenciesCacheSeconds`), `Cache-Control: no-store`. **Never part of `/health/ready`** (the API is ready without Ollama or Qdrant). It replaces an anonymous `/health/dependencies` that the deployed proxy could not reach (only `/health/live` and `/health/ready` are forwarded) |
| `GET /` | anonymous | plain text banner |

Swagger UI is enabled in Development only. The OpenAPI document lists every route with its status codes and
`ProblemDetails` bodies; the multipart request body of the two upload routes is read as a stream and is therefore
described in this document rather than as a form schema.
