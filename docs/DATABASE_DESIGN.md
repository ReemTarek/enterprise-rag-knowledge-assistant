# Database Design

SQL Server 2022, EF Core (code first). Context: `AppDbContext`; configurations in
`src/EnterpriseRag.Infrastructure/Persistence/Configurations`. All `DateTime` values are stored and read as UTC
(value converter). Enums are stored as strings.

## Tables

### Users
`Id` (PK, GUID v7), `Email` (nvarchar 256), `DisplayName` (200), `PasswordHash` (512), `GlobalRole` (nvarchar 32:
`User`/`Admin`), `IsActive`, `MustChangePassword`, `FailedLoginCount`, `LockoutEndUtc`, `IsDeleted`, `DeletedAt`,
`CreatedAt`, `UpdatedAt`, `CreatedBy`, `UpdatedBy` (200).
- Index `IX_Users_Email`: **unique, filtered `WHERE [IsDeleted] = 0`** - an email is unique among live accounts and can be
  reused after a soft delete. Emails are stored lower-case.

### KnowledgeBases
`Id` (PK), `Name` (200), `Description` (2000, null), `PermissionVersion` (int), `RowVersion` (`rowversion`, concurrency
token and ETag source), soft-delete and audit columns as above.

### KnowledgeBaseUsers
Composite PK `(KnowledgeBaseId, UserId)` (the unique one-membership-per-user constraint), `Role` (nvarchar 32:
`Viewer`/`Editor`/`Owner`).
- Index `IX_KnowledgeBaseUsers_UserId_KnowledgeBaseId` for "which KBs can this user see".
- FK to KnowledgeBases: **cascade**. FK to Users: **restrict** (users are soft-deleted, never hard-deleted).

### RefreshTokens
`Id` (PK), `UserId`, `TokenHash` (128), `FamilyId`, `ExpiresAt`, `RevokedAt` (null), `ReplacedByTokenHash` (128, null),
`RowVersion` (shadow `rowversion`: two requests rotating the same token cannot both succeed).
- Index `IX_RefreshTokens_TokenHash` (unique); index `IX_RefreshTokens_UserId_FamilyId`.
- FK to Users: **cascade**.

### AuditLogs
`Id` (PK), `Action` (200), `ActorId` (200, null), `TargetType` (200), `TargetId` (200), `OccurredAt`, `DetailsJson`
(nvarchar(max), null). Index on `OccurredAt`. Append-only via an EF interceptor (bulk SQL bypasses it; DB-level
enforcement planned for Phase 10).

## Global behaviours
- Soft-delete query filter on every `SoftDeletableEntity` (Users, KnowledgeBases).
- `AuditableEntityInterceptor` fills `CreatedAt/By`, `UpdatedAt/By` from the clock and the current user.
- `SaveChangesAsync` maps `DbUpdateConcurrencyException` to `ConcurrencyConflictException` (knowledge bases, 412) or
  `ConflictException` (other, 409), unique-key violations (SQL 2601/2627) to `ConflictException`, and clears the change
  tracker on either.

## Migrations
1. `20261118172517_InitialCreate` - AuditLogs.
2. `20261118191226_AddIdentityAndKnowledgeBases` - Users, KnowledgeBases, KnowledgeBaseUsers, RefreshTokens and indexes.

Apply with the command in `docs/INFRASTRUCTURE.md`. The API never migrates automatically; the admin seed only runs when the
schema is current (it skips with a warning if the database is unreachable or has pending migrations).

## Document versions: active-content index (Phase 4, migration `WidenActiveHashIndex`)
`IX_DocumentVersions_KnowledgeBaseId_Sha256` is unique on `(KnowledgeBaseId, Sha256)` filtered
`WHERE [Status] IN (2, 3, 4) AND [Sha256] IS NOT NULL` (Uploaded, Processing, Indexed; the set the upload duplicate check
uses). Phase 3 filtered on Uploaded only, which would have let the same bytes in twice once the Worker moved a version to
Processing/Indexed. Failed, Deleting and Deleted versions leave the index, so the content can be uploaded again. The
migration only drops and recreates the index (no data change; existing data cannot violate the wider filter unless a
duplicate was already stored under a status the old filter ignored, in which case the migration fails loudly).

## IndexConfigurations and DocumentChunks (Phase 4, migration `AddIndexConfigurationAndChunks`)
`IndexConfigurations`: `EmbeddingModel`, `Dimensions`, `CollectionName` (unique, `chunks-{slug(model)}-{dimensions}-{LAST 8 hex of the id}`: v7 ids share leading hex; always use the stored value, never re-derive it), `ChunkSize`, `ChunkOverlap`, `Status` (0 Building, 1 Active, 2 Retired), `ActivatedAt`, audit columns. Two filtered unique indexes on `Status` (`UX_IndexConfigurations_SingleActive` where `[Status] = 1`, `UX_IndexConfigurations_SingleBuilding` where `[Status] = 0`) allow one Active and one Building configuration; a second one is a unique-key violation surfaced as `ConflictException`. Any number may be Retired.
`DocumentChunks`: metadata only, never text (`KnowledgeBaseId`, `DocumentId`, `VersionId`, `IndexConfigurationId`, `ChunkIndex`, `TokenCount`, `PageStart`, `PageEnd`, `Heading`, `TextSha256`). Unique `(VersionId, IndexConfigurationId, ChunkIndex)` so a retry or rebuild overwrites; the FK to `DocumentVersions` cascades (purge removes chunks), the FK to `IndexConfigurations` is restrict. `IAppDbContext.RemoveChunksOfVersionAsync` deletes the rows of one version under one configuration (`ExecuteDelete`).

## Indexing state (Phase 4 Task 6, migration `AddIndexingState`)
`DocumentVersions` gains `IndexConfigurationId` (the configuration it was indexed under, no FK), `ChunkCount`, `ProcessingStartedAt` (heartbeat for the stale sweep), `ProcessingAttempts` (default 0; incremented and saved when a worker claims the version, before parsing), `NextAttemptAt` (retry time for transient failures) and `WarningCode` (max 64, e.g. `arabic_pdf_low_quality`). `Documents` gains `IndexedVersionId` (the version whose vectors are active; forward-only, no FK). The filtered index `IX_DocumentVersions_Status_CreatedAt_PendingWork` on `(Status, CreatedAt)` where `[Status] IN (2, 3, 5)` (Uploaded, Processing, Failed) serves the claim and the stale sweep.

`DocumentChunks.Heading` is derived from the document's own text (a DOCX heading, truncated to 300 characters (`DocumentChunk.MaxHeadingLength`, also the column length)), so it is **content**, not harmless metadata: treat it like the document for retention and purge. Soft deletion does not remove it immediately (the rows are metadata only and never served to users); the reconcile pass (default every 10 minutes while the Worker runs; not for documents of a deleted knowledge base) or at the latest the purge (default 60 minutes after deletion) removes them (`IAppDbContext.RemoveChunksOfDocumentAsync`) together with the vectors, the stored objects and the document and version rows. Failure reason codes added by the indexing work: `database_unavailable` (transient: a failing or unreachable SQL Server seen while indexing) and `duplicate_content` (terminal: the content hash is already active in the knowledge base, so the version can never be indexed).

## Rebuild and purge effects (Phase 4 Task 7)
No schema change. A model-change rebuild writes `DocumentChunks` rows under the Building configuration, then (after activation) points `DocumentVersions.IndexConfigurationId` at it (`Document.MarkVersionReindexed`) and deletes the old configuration's rows for that version; a crash in between leaves inert duplicate metadata rows under the retired configuration that the purge removes with the version. The purge deletes a document's chunk rows with `IAppDbContext.RemoveChunksOfDocumentAsync` before its objects and rows, and also purges the documents of knowledge bases soft-deleted longer than the grace window (`IAppDbContext.AllKnowledgeBases`, soft-delete filter bypassed for the system job only).

## Retrieval and answers (Phase 4 Tasks 8-10)
No schema change. What the question path reads: `KnowledgeBases` + `KnowledgeBaseMembers` (access, through `IAccessPolicy`; only live knowledge bases), `IndexConfigurations` (the Active row names the collection to search and must match the live embedding model and dimensions), and for every Qdrant hit `Documents` (live, in that knowledge base, `IndexedVersionId` = the hit's version) and `DocumentVersions` (`Status = Indexed`, `VersionNumber`). **The chunk text is not in SQL**: the only copy lives in the Qdrant payload, so the snippet shown to the user comes from the index and the title from SQL (a rename is never stale). Audit actions `rag.question.asked` (`KnowledgeBaseId`, `QuestionLength`) and `rag.answer.produced` (`KnowledgeBaseId`, `Chunks`, `Citations`, `Insufficient`, `Language`): ids, counts and flags only, never question, answer or chunk text. The access matrix against a real SQL Server and a real Qdrant is `RetrievalAccessMatrixTests` (member, non-member, removed member, soft-deleted knowledge base, deleted document before purge, replaced version, two versions flagged active, a rebuild in progress, a retired collection).
