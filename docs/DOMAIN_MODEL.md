# Domain Model

As implemented at the end of Phase 2a (`src/EnterpriseRag.Domain`, no framework dependencies).

## Base types

- `Entity`: `Id` (GUID v7, generated on construction).
- `AuditableEntity`: `CreatedAt`, `UpdatedAt`, `CreatedBy`, `UpdatedBy` (set by an EF interceptor; `CreatedAt/By` are never modified).
- `SoftDeletableEntity`: `IsDeleted`, `DeletedAt`. `MarkDeleted(utcNow)` requires a UTC `DateTime` and throws `DomainException`
  if already deleted. A global query filter hides deleted rows.
- `DomainException`: a business rule was violated (mapped to HTTP 400, or to 409 where the handler translates it).

## User (`SoftDeletableEntity`)

Fields: `Email`, `DisplayName`, `PasswordHash`, `GlobalRole` (`User` | `Admin`), `IsActive`, `MustChangePassword`,
`FailedLoginCount`, `LockoutEndUtc`.

Invariants:
- Created only via `User.Create(email, displayName, passwordHash, role, mustChangePassword)`: email and display name are
  required; email is trimmed and lower-cased, display name trimmed.
- `RegisterFailedLogin(utcNow, maxAttempts, lockout)`: UTC required; increments the counter; at `maxAttempts` sets
  `LockoutEndUtc = utcNow + lockout` and resets the counter to 0.
- `RegisterSuccessfulLogin()` clears the counter and the lockout. `IsLockedOut(utcNow)` is `LockoutEndUtc > utcNow` (UTC required).
- `Deactivate()` sets `IsActive = false` (there is no reactivation yet). `SetPassword(hash, mustChange)`.
- Only `Admin` is a global role; it grants user administration, never knowledge-base access.

## RefreshToken (`Entity`)

`UserId`, `TokenHash` (SHA-256, base64url; the raw value is never stored), `FamilyId` (one login = one family),
`ExpiresAt`, `RevokedAt`, `ReplacedByTokenHash`. `IsActive(utcNow)` = not revoked and not expired. A shadow rowversion on
the table makes concurrent rotation of one token fail.

## KnowledgeBase (`SoftDeletableEntity`, aggregate root)

Fields: `Name` (1-200 chars after trim), `Description` (optional, max 2000 at the application/DB level), `PermissionVersion`,
`RowVersion`, `Members` (read-only collection of `KnowledgeBaseUser`).

Invariants:
- `Create(name, description, ownerId)`: the creator is the first member with role Owner; `PermissionVersion` starts at 1.
- `AddMember`: a user can be a member only once (`DomainException` otherwise); increments `PermissionVersion`.
- `ChangeMemberRole`: unchanged role is a no-op (no version bump); demoting the last Owner is rejected; bumps `PermissionVersion`.
- `RemoveMember`: removing the last Owner is rejected; bumps `PermissionVersion`.
- A knowledge base always keeps at least one Owner.
- `RoleOf(userId)` returns the member's role or null.

## KnowledgeBaseUser

`(KnowledgeBaseId, UserId)` identifies the membership; `Role` is `KnowledgeBaseRole` ordered Viewer(0) < Editor(1) < Owner(2),
so a higher role includes the rights of lower ones. The authorization rule lives in `IAccessPolicy` (Application).

## AuditLog (`Entity`)

`Action`, `ActorId`, `TargetType`, `TargetId`, `OccurredAt`, `DetailsJson`. Append-only: persistence rejects updates and deletes.

## IndexConfiguration (`AuditableEntity`) and DocumentChunk (`Entity`) (Phase 4)

`IndexConfiguration` is one embedding model + dimensions + chunking recipe and the vector collection holding its points (`CollectionName`). `Status` is Building, Active or Retired; legal transitions: Building to Active, Active to Retired, Building to Retired (`Activate`, `Retire`). A collection never holds two models or dimensions: a model change is a second (Building) configuration, switched in atomically. `IndexConfigurationService.GetActiveAsync` throws `IndexMismatchException` when no Active exists or the configured model or dimensions differ from it, and is called on every ingest and query. `ActivateAsync` does not re-verify the Building row's model or dimensions against the live options (it fails safe: `GetActiveAsync` then throws `IndexMismatch`). `IndexConfiguration` has no row version (last-writer-wins); the filtered unique indexes still prevent two Active or two Building rows.
`DocumentChunk` is chunk metadata only (version, index configuration, index, token count, pages, heading, SHA-256 of the text); the text is never stored in SQL.

## Application-level exception semantics

| Exception | HTTP | Use |
|---|---|---|
| `ValidationException` (FluentValidation) | 400 | malformed input |
| `DomainException` | 400 | invariant violated and not translated by the handler |
| `AuthenticationFailedException` | 401 | generic credentials failure |
| `AccessDeniedException` | 403 | known caller, insufficient role |
| `NotFoundException` | 404 | missing or not visible |
| `ConflictException` | 409 | duplicate, last owner, state conflict, unique-key violation |
| `ConcurrencyConflictException` (subclass of Conflict) | 412 | stale knowledge-base rowversion |

## Indexing lifecycle (Phase 4 Task 6)
`DocumentVersion`: Uploaded -> Processing (`BeginProcessing`, increments `ProcessingAttempts`, clears error/warning/next attempt) -> Indexed (`CompleteIndexing`: configuration id, chunk count, optional `WarningCode`) or Failed (`FailProcessing(code, nextAttemptAt)`; a null next attempt is final). A Failed version without a stored hash cannot be reprocessed. `Document.StartProcessing/TouchProcessing/MarkVersionIndexed/FailProcessing` drive it; `IndexedVersionId` only moves forward (`MarkVersionIndexed` returns the previous pointer, or null when the pointer did not move, i.e. the run was superseded by a newer indexed version).

## Retrieval and answers (Phase 4 Tasks 8-10)

No new entities. Answers are computed, not stored: `AnswerDto` (text, citations of chunk id, document id, version id, ordinal, page, score) exists only in the response. A hit is usable only when SQL says the document is live, `Document.IndexedVersionId` equals the hit's version and that version is `Indexed`; this rule, not Qdrant, is the access and freshness authority (tested against real SQL and real Qdrant in `RetrievalAccessMatrixTests`).
