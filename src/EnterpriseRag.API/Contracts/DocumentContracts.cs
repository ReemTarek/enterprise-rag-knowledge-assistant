namespace EnterpriseRag.API.Contracts;

/// <summary>Body of <c>PATCH /api/knowledge-bases/{id}/documents/{documentId}</c>; the row version travels in the required <c>If-Match</c> header.</summary>
public sealed record RenameDocumentRequest(string Title);
