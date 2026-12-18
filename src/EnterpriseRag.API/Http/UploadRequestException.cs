namespace EnterpriseRag.API.Http;

/// <summary>
/// The upload request itself is unusable (not multipart, no file part, malformed body). Carries the status (400 or 415) and
/// a client-safe detail; mapped by <c>GlobalExceptionHandler</c>.
/// </summary>
public sealed class UploadRequestException(int statusCode, string detail) : Exception(detail)
{
    public int StatusCode { get; } = statusCode;
}
