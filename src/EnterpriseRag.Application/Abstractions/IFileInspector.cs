using EnterpriseRag.Domain.Documents;

namespace EnterpriseRag.Application.Abstractions;

/// <summary>
/// Validates an uploaded file while streaming it into storage — the single place where file bytes are read on upload.
/// Application never buffers whole files: the handler hands the request stream straight to this port.
/// </summary>
/// <remarks>
/// Contract for implementations:
/// <list type="bullet">
/// <item>Validate the leading bytes (magic bytes) against the allow-listed type implied by
/// <paramref name="declaredFileName"/>'s extension (PDF, DOCX, TXT) before/while writing.</item>
/// <item>Copy the content to <see cref="IFileStorageService.SaveAsync"/> under <paramref name="storageKey"/>, computing
/// the SHA-256 and the byte count on the fly; enforce <paramref name="maxBytes"/> while streaming (never trust
/// Content-Length) and abort as soon as it is exceeded.</item>
/// <item>On any rejection or failure delete the (partial) object before throwing. Rejections throw
/// <see cref="Common.FileRejectedException"/> with one of the codes in <see cref="Common.FileRejectionCodes"/>:
/// <c>empty</c>, <c>too_large</c>, <c>unsupported_type</c>, <c>content_mismatch</c>, <c>corrupt</c>.
/// Other failures (I/O, cancellation) propagate unchanged.</item>
/// </list>
/// The handler additionally deletes the object as compensation for every failure, so a misbehaving implementation
/// cannot leave orphans behind on the normal error paths.
/// </remarks>
public interface IFileInspector
{
    Task<FileInspectionResult> InspectAndStoreAsync(
        Stream content, string declaredFileName, long maxBytes, string storageKey, CancellationToken ct);
}

/// <param name="Type">The type detected from the content.</param>
/// <param name="Sha256Hex">SHA-256 of the stored bytes as 64 hexadecimal characters.</param>
/// <param name="SizeBytes">Number of bytes stored (at least 1).</param>
public sealed record FileInspectionResult(DetectedFileType Type, string Sha256Hex, long SizeBytes);
