using EnterpriseRag.Application.Common;
using EnterpriseRag.Shared.Options;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace EnterpriseRag.API.Http;

/// <summary>
/// Streaming reader for the upload endpoints: <c>multipart/form-data</c> with an optional <c>title</c> field (which must
/// come BEFORE the file) and exactly one <c>file</c> part. The file part's stream is handed to the callback while the
/// request is still being received — nothing is buffered, no form is parsed, and parts after the file are never read.
/// </summary>
public static class MultipartUpload
{
    /// <summary>Request-size allowance on top of the file cap for the multipart envelope and the title.</summary>
    public const long EnvelopeOverheadBytes = 1024 * 1024;

    private const int MaxTitleBytes = 4096;
    private const int MaxBoundaryLength = 70; // RFC 2046

    public static async Task<T> ReadFileAsync<T>(
        HttpRequest request, StorageOptions options, Func<string?, string, Stream, Task<T>> onFile, CancellationToken ct)
    {
        var limit = options.MaxFileSizeBytes + EnvelopeOverheadBytes;
        // Only the upload endpoints get the raised request-size limit (the server default is much smaller).
        var feature = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is { IsReadOnly: false })
        {
            feature.MaxRequestBodySize = limit;
        }

        if (request.ContentLength > limit)
        {
            throw new FileRejectedException(FileRejectionCodes.TooLarge);
        }

        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var mediaType)
            || !mediaType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            throw new UploadRequestException(StatusCodes.Status415UnsupportedMediaType, "The request must be multipart/form-data.");
        }

        var boundary = HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value;
        if (string.IsNullOrWhiteSpace(boundary) || boundary.Length > MaxBoundaryLength)
        {
            throw new UploadRequestException(StatusCodes.Status400BadRequest, "The multipart boundary is missing or invalid.");
        }

        var reader = new MultipartReader(boundary, request.Body)
        {
            HeadersCountLimit = 16,
            HeadersLengthLimit = 8 * 1024,
            BodyLengthLimit = limit,
        };

        string? title = null;
        while (true)
        {
            MultipartSection? section;
            try
            {
                section = await reader.ReadNextSectionAsync(ct);
            }
            catch (Exception ex) when (IsMalformedBody(ex))
            {
                throw new UploadRequestException(StatusCodes.Status400BadRequest, "The multipart body is malformed.");
            }

            if (section is null)
            {
                throw new UploadRequestException(StatusCodes.Status400BadRequest, "The request must contain a 'file' part.");
            }

            if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition)
                || !disposition.DispositionType.Equals("form-data", StringComparison.OrdinalIgnoreCase))
            {
                throw new UploadRequestException(StatusCodes.Status400BadRequest, "A multipart section has no valid Content-Disposition.");
            }

            var name = HeaderUtilities.RemoveQuotes(disposition.Name).Value;
            if (string.Equals(name, "title", StringComparison.Ordinal))
            {
                title = await ReadTitleAsync(section.Body, ct);
            }
            else if (string.Equals(name, "file", StringComparison.Ordinal))
            {
                var fileName = disposition.FileNameStar.HasValue ? disposition.FileNameStar.Value : disposition.FileName.Value;
                fileName = HeaderUtilities.RemoveQuotes(fileName).Value;
                if (string.IsNullOrEmpty(fileName))
                {
                    throw new UploadRequestException(StatusCodes.Status400BadRequest, "The 'file' part needs a file name.");
                }

                await using var body = new GuardedBodyStream(section.Body);
                return await onFile(title, fileName, body);
            }
            else
            {
                throw new UploadRequestException(StatusCodes.Status400BadRequest, "Only the 'title' and 'file' parts are accepted.");
            }
        }
    }

    private static async Task<string?> ReadTitleAsync(Stream body, CancellationToken ct)
    {
        var buffer = new byte[MaxTitleBytes + 1];
        var total = 0;
        try
        {
            int read;
            while (total < buffer.Length && (read = await body.ReadAsync(buffer.AsMemory(total), ct)) > 0)
            {
                total += read;
            }
        }
        catch (Exception ex) when (IsMalformedBody(ex))
        {
            throw new UploadRequestException(StatusCodes.Status400BadRequest, "The multipart body is malformed.");
        }

        if (total > MaxTitleBytes)
        {
            throw new UploadRequestException(StatusCodes.Status400BadRequest, "The title is too long.");
        }

        string text;
        try
        {
            text = new System.Text.UTF8Encoding(false, throwOnInvalidBytes: true).GetString(buffer, 0, total);
        }
        catch (System.Text.DecoderFallbackException)
        {
            throw new UploadRequestException(StatusCodes.Status400BadRequest, "The title is not valid UTF-8.");
        }

        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    // Parse failures of the multipart framing. A Kestrel BadHttpRequestException (413, timeout, ...) is not one of them:
    // it keeps its own status.
    private static bool IsMalformedBody(Exception ex) =>
        ex is InvalidDataException || (ex is IOException && ex is not BadHttpRequestException);

    /// <summary>Turns framing errors raised while the file is being read into a 400; everything else passes through.</summary>
    private sealed class GuardedBodyStream(Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try
            {
                return await inner.ReadAsync(buffer, cancellationToken);
            }
            catch (Exception ex) when (IsMalformedBody(ex))
            {
                throw new UploadRequestException(StatusCodes.Status400BadRequest, "The multipart body is malformed.");
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException("Synchronous reads are not allowed on the request body.");

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
