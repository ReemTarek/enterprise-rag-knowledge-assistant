using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace EnterpriseRag.Infrastructure.Tests.Storage;

/// <summary>
/// Minimal in-process S3 look-alike (path-style, one bucket) so the real AWS SDK code path of the S3 adapter runs in
/// tests without any cloud resource or container: PutObject, GetObject, HeadObject, DeleteObject and multipart upload.
/// Not a faithful S3: it only implements what the adapter calls.
/// </summary>
public sealed class FakeS3Server : IDisposable
{
    private readonly HttpListener _listener;
    private readonly ConcurrentDictionary<string, byte[]> _objects = new();
    private readonly ConcurrentDictionary<string, SortedDictionary<int, byte[]>> _uploads = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    public FakeS3Server(string bucket)
    {
        Bucket = bucket;
        // The free port is probed and released before the listener binds it, so another process (or a parallel test run) can
        // take it in between: retry with a new port instead of failing the test.
        for (var attempt = 1; ; attempt++)
        {
            var listener = new HttpListener();
            var url = $"http://127.0.0.1:{FreePort()}/";
            listener.Prefixes.Add(url);
            try
            {
                listener.Start();
            }
            catch (HttpListenerException) when (attempt < 10)
            {
                listener.Close();
                continue;
            }

            _listener = listener;
            Url = url;
            break;
        }

        _loop = Task.Run(AcceptLoop);
    }

    public string Bucket { get; }

    public string Url { get; }

    /// <summary>Request headers seen on object uploads (to assert server-side encryption and ACL handling).</summary>
    public ConcurrentBag<Dictionary<string, string>> UploadHeaders { get; } = [];

    public int ObjectCount => _objects.Count;

    public int OpenMultipartUploads => _uploads.Count;

    public int PartCount { get; private set; }

    public int MaxPartBytes { get; private set; }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Close();
        try
        {
            _loop.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
        }
    }

    private static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private async Task AcceptLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync();
            }
            catch (Exception) when (_stop.IsCancellationRequested || !_listener.IsListening)
            {
                return;
            }

            _ = Task.Run(() => Handle(ctx));
        }
    }

    private async Task Handle(HttpListenerContext ctx)
    {
        try
        {
            var req = ctx.Request;
            var path = Uri.UnescapeDataString(req.Url!.AbsolutePath.TrimStart('/'));
            if (!path.StartsWith(Bucket + "/", StringComparison.Ordinal))
            {
                Error(ctx, 404, "NoSuchBucket");
                return;
            }

            var key = path[(Bucket.Length + 1)..];
            var query = req.QueryString;
            switch (req.HttpMethod)
            {
                case "PUT" when query["partNumber"] is { } part:
                    var uploadId = query["uploadId"]!;
                    if (!_uploads.TryGetValue(uploadId, out var parts))
                    {
                        Error(ctx, 404, "NoSuchUpload");
                        return;
                    }

                    var partBytes = await ReadBody(req);
                    lock (parts)
                    {
                        parts[int.Parse(part)] = partBytes;
                        PartCount++;
                        MaxPartBytes = Math.Max(MaxPartBytes, partBytes.Length);
                    }

                    ctx.Response.AddHeader("ETag", "\"" + Convert.ToHexStringLower(MD5.HashData(partBytes)) + "\"");
                    ctx.Response.StatusCode = 200;
                    break;

                case "PUT":
                    RecordHeaders(req);
                    var body = await ReadBody(req);
                    _objects[key] = body;
                    ctx.Response.AddHeader("ETag", "\"" + Convert.ToHexStringLower(MD5.HashData(body)) + "\"");
                    ctx.Response.StatusCode = 200;
                    break;

                case "POST" when req.Url!.Query.TrimStart('?').Split('&').Any(p => p == "uploads" || p.StartsWith("uploads=", StringComparison.Ordinal)):
                    RecordHeaders(req);
                    var id = Guid.NewGuid().ToString("N");
                    _uploads[id] = [];
                    Xml(ctx, $"<InitiateMultipartUploadResult><Bucket>{Bucket}</Bucket><Key>{key}</Key><UploadId>{id}</UploadId></InitiateMultipartUploadResult>");
                    break;

                case "POST" when query["uploadId"] is { } completeId:
                    await ReadBody(req);
                    if (!_uploads.TryRemove(completeId, out var done))
                    {
                        Error(ctx, 404, "NoSuchUpload");
                        return;
                    }

                    _objects[key] = done.Values.SelectMany(p => p).ToArray();
                    Xml(ctx, $"<CompleteMultipartUploadResult><Bucket>{Bucket}</Bucket><Key>{key}</Key><ETag>&quot;{Convert.ToHexStringLower(MD5.HashData(_objects[key]))}-{done.Count}&quot;</ETag></CompleteMultipartUploadResult>");
                    break;

                case "DELETE" when query["uploadId"] is { } abortId:
                    _uploads.TryRemove(abortId, out _);
                    ctx.Response.StatusCode = 204;
                    break;

                case "DELETE":
                    _objects.TryRemove(key, out _);
                    ctx.Response.StatusCode = 204;
                    break;

                case "GET" or "HEAD":
                    if (!_objects.TryGetValue(key, out var data))
                    {
                        Error(ctx, 404, "NoSuchKey");
                        return;
                    }

                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "application/octet-stream";
                    ctx.Response.AddHeader("ETag", "\"" + Convert.ToHexStringLower(MD5.HashData(data)) + "\"");
                    ctx.Response.ContentLength64 = data.Length;
                    if (req.HttpMethod == "GET")
                    {
                        await ctx.Response.OutputStream.WriteAsync(data);
                    }

                    break;

                default:
                    Console.Error.WriteLine($"FakeS3: unhandled {req.HttpMethod} {req.Url}");
                    Error(ctx, 400, "InvalidRequest");
                    return;
            }

            ctx.Response.Close();
        }
        catch (Exception)
        {
            try
            {
                ctx.Response.Abort();
            }
            catch (Exception)
            {
            }
        }
    }

    private void RecordHeaders(HttpListenerRequest req)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in req.Headers)
        {
            headers[name] = req.Headers[name] ?? string.Empty;
        }

        UploadHeaders.Add(headers);
    }

    private static void Error(HttpListenerContext ctx, int status, string code)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/xml";
        var bytes = Encoding.UTF8.GetBytes($"<?xml version=\"1.0\"?><Error><Code>{code}</Code><Message>{code}</Message></Error>");
        ctx.Response.ContentLength64 = ctx.Request.HttpMethod == "HEAD" ? 0 : bytes.Length;
        if (ctx.Request.HttpMethod != "HEAD")
        {
            ctx.Response.OutputStream.Write(bytes);
        }

        ctx.Response.Close();
    }

    private static void Xml(HttpListenerContext ctx, string xml)
    {
        var bytes = Encoding.UTF8.GetBytes("<?xml version=\"1.0\"?>" + xml);
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "application/xml";
        ctx.Response.ContentLength64 = bytes.Length;
        ctx.Response.OutputStream.Write(bytes);
    }

    /// <summary>Reads the body, decoding aws-chunked framing if the SDK used it.</summary>
    private static async Task<byte[]> ReadBody(HttpListenerRequest req)
    {
        using var ms = new MemoryStream();
        await req.InputStream.CopyToAsync(ms);
        var raw = ms.ToArray();
        var encoding = req.Headers["Content-Encoding"] ?? string.Empty;
        var streaming = (req.Headers["x-amz-content-sha256"] ?? string.Empty).StartsWith("STREAMING-", StringComparison.Ordinal);
        if (!encoding.Contains("aws-chunked", StringComparison.OrdinalIgnoreCase) && !streaming)
        {
            return raw;
        }

        var output = new MemoryStream();
        var pos = 0;
        while (pos < raw.Length)
        {
            var lineEnd = Array.IndexOf(raw, (byte)'\r', pos);
            var header = Encoding.ASCII.GetString(raw, pos, lineEnd - pos);
            var size = Convert.ToInt32(header.Split(';')[0], 16);
            pos = lineEnd + 2;
            if (size == 0)
            {
                break;
            }

            output.Write(raw, pos, size);
            pos += size + 2;
        }

        return output.ToArray();
    }
}
