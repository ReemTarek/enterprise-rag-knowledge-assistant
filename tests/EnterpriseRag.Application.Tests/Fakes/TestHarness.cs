using EnterpriseRag.Application.Auth;
using EnterpriseRag.Application.Conversations;
using EnterpriseRag.Application.Documents;
using EnterpriseRag.Application.KnowledgeBases;
using EnterpriseRag.Application.Security;
using EnterpriseRag.Application.Users;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Domain.Identity;
using EnterpriseRag.Domain.KnowledgeBases;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Application.Tests.Fakes;

/// <summary>Wires every handler against in-memory fakes; one instance per test.</summary>
public sealed class TestHarness
{
    public const string DefaultPassword = "Correct-Horse-42";

    public TestHarness()
    {
        Tokens = new FakeTokenService(Clock);
        Inspector = new FakeFileInspector(Storage);
    }

    public FakeClock Clock { get; } = new(new DateTime(2026, 11, 18, 12, 0, 0, DateTimeKind.Utc));

    public InMemoryAppDbContext Db { get; } = new();

    public InMemoryQueryExecutor Query { get; } = new();

    public FakePasswordHasher Hasher { get; } = new();

    public FakeTokenService Tokens { get; }

    public FakeAuditLogger Audit { get; } = new();

    public FakeCurrentUser CurrentUser { get; } = new();

    public SecurityOptions Security { get; } = new();

    public AccessPolicy Policy => new(Db, Query, CurrentUser);

    public User AddUser(string email, string displayName = "Some User", string password = DefaultPassword,
        GlobalRole role = GlobalRole.User, bool active = true, bool mustChange = false)
    {
        var user = User.Create(email, displayName, Hasher.Hash(password), role, mustChange);
        if (!active)
        {
            user.Deactivate();
        }

        Db.Add(user);
        return user;
    }

    public void SignInAs(User user) => CurrentUser.Set(user.Id, user.GlobalRole == GlobalRole.Admin);

    public KnowledgeBase AddKnowledgeBase(string name, Guid ownerId)
    {
        var kb = KnowledgeBase.Create(name, null, ownerId);
        Db.Add(kb);
        return kb;
    }

    public LoginHandler Login() => new(Db, Query, Hasher, Tokens, Clock, Security, Audit);

    public RefreshHandler Refresh() => new(Db, Query, Tokens, Clock, Audit);

    public LogoutHandler Logout() => new(Db, Query, Tokens, Clock, Audit);

    public ChangePasswordHandler ChangePassword() => new(Db, Query, Hasher, Tokens, Clock, CurrentUser, Security, Audit);

    public CreateUserHandler CreateUser() => new(Db, Query, Hasher, CurrentUser, Audit);

    public ListUsersHandler ListUsers() => new(Db, Query, CurrentUser);

    public DeactivateUserHandler DeactivateUser() => new(Db, Query, CurrentUser, Clock, Audit);

    public ResetPasswordHandler ResetPassword() => new(Db, Query, Hasher, CurrentUser, Clock, Audit);

    public SearchUserDirectoryHandler SearchDirectory() => new(Db, Query, CurrentUser);

    public GetCurrentUserHandler GetCurrentUser() => new(Db, Query, CurrentUser);

    public CreateKnowledgeBaseHandler CreateKnowledgeBase() => new(Db, CurrentUser, Audit);

    public ListKnowledgeBasesHandler ListKnowledgeBases() => new(Db, Query, CurrentUser);

    public GetKnowledgeBaseHandler GetKnowledgeBase() => new(Policy, CurrentUser);

    public UpdateKnowledgeBaseHandler UpdateKnowledgeBase() => new(Db, Policy, CurrentUser, Audit);

    public DeleteKnowledgeBaseHandler DeleteKnowledgeBase() => new(Db, Policy, Clock, Audit);

    public AddMemberHandler AddMember() => new(Db, Query, Policy, Audit);

    public ChangeMemberRoleHandler ChangeMemberRole() => new(Db, Query, Policy, Audit);

    public RemoveMemberHandler RemoveMember() => new(Db, Policy, Audit);

    public ListMembersHandler ListMembers() => new(Db, Query, Policy);

    public FakeFileStorage Storage { get; } = new();

    public FakeFileInspector Inspector { get; }

    public FakeFileScanner Scanner { get; } = new();

    public StorageOptions StorageOptions { get; } = new() { Local = { RootPath = "unused" } };

    public UploadDocumentHandler UploadDocument() =>
        new(Db, Query, Policy, CurrentUser, Inspector, Scanner, Storage, StorageOptions, Clock, Audit);

    public ReplaceDocumentVersionHandler ReplaceDocumentVersion() =>
        new(Db, Query, Policy, CurrentUser, Inspector, Scanner, Storage, StorageOptions, Clock, Audit);

    public ListDocumentsHandler ListDocuments() => new(Db, Query, Policy);

    public GetDocumentHandler GetDocument() => new(Db, Query, Policy);

    public DownloadDocumentVersionHandler DownloadDocumentVersion() => new(Db, Query, Policy, Storage, Audit);

    public RenameDocumentHandler RenameDocument() => new(Db, Query, Policy, Audit);

    public DeleteDocumentHandler DeleteDocument() => new(Db, Query, Policy, Clock, Audit);

    public MessageSourceResolver MessageSources() => new(Db, Query);

    public CreateConversationHandler CreateConversation() => new(Db, Query, Policy, CurrentUser, Clock, Audit);

    public ListConversationsHandler ListConversations() => new(Db, Query, Policy, CurrentUser);

    public GetConversationHandler GetConversation() => new(Db, Query, Policy, CurrentUser);

    public RenameConversationHandler RenameConversation() => new(Db, Query, Policy, CurrentUser, Clock, Audit);

    public DeleteConversationHandler DeleteConversation() => new(Db, Query, Policy, CurrentUser, Audit);

    public ListMessagesHandler ListMessages() => new(Db, Query, Policy, CurrentUser, MessageSources());

    public InMemoryVectorStore VectorStore { get; } = new();

    private FaultInjectingVectorStore? _vectors;

    /// <summary>The vector store as handlers see it: the in-memory store behind a call log and fault hooks.</summary>
    public FaultInjectingVectorStore Vectors => _vectors ??= new FaultInjectingVectorStore(VectorStore);

    public PurgeDeletedDocumentsHandler PurgeDeletedDocuments() => new(Db, Query, Storage, Vectors, StorageOptions, Clock, Audit);

    /// <summary>Seeds a committed document with one version per status (Uploaded versions get a hash and an object).</summary>
    public Document AddDocument(Guid kbId, string title, params DocumentVersionStatus[] statuses)
    {
        var doc = Document.Create(kbId, title, Guid.NewGuid());
        doc.CreatedAt = Clock.UtcNow;
        foreach (var status in statuses)
        {
            var versionId = Guid.CreateVersion7();
            var key = StorageKeys.For(kbId, doc.Id, versionId);
            var v = doc.AddVersion(title + ".pdf", DetectedFileType.Pdf, key, Clock.UtcNow);
            v.Id = versionId;
            if (status == DocumentVersionStatus.Pending)
            {
                continue;
            }

            doc.MarkVersionUploading(v.Id);
            if (status == DocumentVersionStatus.Failed)
            {
                doc.MarkVersionFailed(v.Id, "storage_error");
            }
            else if (status == DocumentVersionStatus.Uploaded)
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes("%PDF-" + v.Id);
                Storage.Objects[key] = bytes;
                doc.MarkVersionUploaded(v.Id, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)), bytes.Length);
            }
        }

        Db.AddCommitted(doc);
        return doc;
    }
}
