using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Transfer;
using EnterpriseRag.Application.Abstractions;

namespace EnterpriseRag.Infrastructure.Storage;

/// <summary>
/// Stores objects in one S3 (or S3-compatible) bucket. Uploads stream through <see cref="TransferUtility"/>, which sends a
/// single PUT for small streams and a multipart upload for larger ones (aborting the multipart upload on failure), always
/// with SSE-S3 (<c>AES256</c>). No ACL is sent: objects are private by default and blocking public access is bucket
/// configuration (docs/INFRASTRUCTURE.md). A PUT is atomic, so a failed or cancelled upload publishes nothing.
/// </summary>
public sealed class S3FileStorageService(IAmazonS3 client, string bucketName) : IFileStorageService
{
    public async Task SaveAsync(string key, Stream content, CancellationToken ct)
    {
        StorageKeyValidator.Validate(key);
        ArgumentNullException.ThrowIfNull(content);

        using var transfer = new TransferUtility(client);
        await transfer.UploadAsync(
            new TransferUtilityUploadRequest
            {
                BucketName = bucketName,
                Key = key,
                InputStream = content,
                AutoCloseStream = false,
                AutoResetStreamPosition = false,
                ServerSideEncryptionMethod = ServerSideEncryptionMethod.AES256,
                ContentType = "application/octet-stream",
            },
            ct);
    }

    public async Task<Stream> OpenReadAsync(string key, CancellationToken ct)
    {
        StorageKeyValidator.Validate(key);
        try
        {
            var response = await client.GetObjectAsync(new GetObjectRequest { BucketName = bucketName, Key = key }, ct);
            return new ResponseStream(response);
        }
        catch (AmazonS3Exception ex) when (IsMissingObject(ex))
        {
            throw new FileNotFoundException("The stored object does not exist.");
        }
    }

    public async Task DeleteAsync(string key, CancellationToken ct)
    {
        StorageKeyValidator.Validate(key);
        // S3 answers 204 for a missing key, so delete is naturally idempotent.
        await client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = bucketName, Key = key }, ct);
    }

    public async Task<bool> ExistsAsync(string key, CancellationToken ct)
    {
        StorageKeyValidator.Validate(key);
        try
        {
            await client.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = bucketName, Key = key }, ct);
            return true;
        }
        catch (AmazonS3Exception ex) when (IsMissingObject(ex))
        {
            return false;
        }
    }

    private static bool IsMissingObject(AmazonS3Exception ex) =>
        ex.ErrorCode is "NoSuchKey" or "NotFound"
        || (ex.StatusCode == HttpStatusCode.NotFound && ex.ErrorCode is not "NoSuchBucket");

    /// <summary>Hands out the response body and releases the HTTP response when the caller disposes it.</summary>
    private sealed class ResponseStream(GetObjectResponse response) : Stream
    {
        private readonly Stream _inner = response.ResponseStream;

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => response.ContentLength;
        private long _position;

        // The SDK body stream (HashStream) does not support Position, so count what was handed out.
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Count(_inner.Read(buffer, offset, count));
        public override int Read(Span<byte> buffer) => Count(_inner.Read(buffer));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Count(await _inner.ReadAsync(buffer, cancellationToken));

        private int Count(int read)
        {
            _position += read;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                response.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
