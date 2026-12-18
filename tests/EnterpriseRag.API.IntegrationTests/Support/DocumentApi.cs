using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using EnterpriseRag.Domain.KnowledgeBases;
using static EnterpriseRag.API.IntegrationTests.Support.KnowledgeBaseApi;

namespace EnterpriseRag.API.IntegrationTests.Support;

/// <summary>Helpers for the document endpoint tests: file generators, multipart requests, response readers.</summary>
public static class DocumentApi
{
    public static string DocsUrl(Guid kb) => $"{Root}/{kb}/documents";

    public static string DocUrl(Guid kb, Guid doc) => $"{DocsUrl(kb)}/{doc}";

    public static string VersionsUrl(Guid kb, Guid doc) => $"{DocUrl(kb, doc)}/versions";

    public static string ContentUrl(Guid kb, Guid doc, Guid version) => $"{VersionsUrl(kb, doc)}/{version}/content";

    // ---- generators (unique content per call so duplicate detection never fires by accident) ----------------

    public static byte[] Txt(string? text = null) => Encoding.UTF8.GetBytes(text ?? $"Plain text {Guid.NewGuid()}\nsecond line\n");

    public static byte[] Pdf() =>
        Encoding.ASCII.GetBytes($"%PDF-1.4\n% {Guid.NewGuid()}\n1 0 obj\n<< /Type /Catalog >>\nendobj\ntrailer\n<< /Root 1 0 R >>\n%%EOF\n");

    public static byte[] Docx()
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add(zip, "[Content_Types].xml",
                "<?xml version=\"1.0\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"/>");
            Add(zip, "word/document.xml",
                $"<?xml version=\"1.0\"?><w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body><w:p>{Guid.NewGuid()}</w:p></w:body></w:document>");
        }

        return stream.ToArray();

        static void Add(ZipArchive zip, string name, string content)
        {
            var entry = zip.CreateEntry(name);
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            writer.Write(content);
        }
    }

    // ---- requests ------------------------------------------------------------------------------------------

    public static MultipartFormDataContent Multipart(
        byte[] bytes, string fileName, string? title = null, string? partContentType = null, string fieldName = "file")
    {
        var content = new MultipartFormDataContent();
        if (title is not null)
        {
            content.Add(new StringContent(title, Encoding.UTF8), "title");
        }

        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue(partContentType ?? "application/octet-stream");
        content.Add(file, fieldName, fileName);
        return content;
    }

    public static Task<HttpResponseMessage> SendContentAsync(
        HttpClient client, HttpMethod method, string url, string? token, HttpContent? content, string? ifMatch = null,
        CancellationToken ct = default)
    {
        var request = new HttpRequestMessage(method, url) { Content = content };
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        return client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    public static Task<HttpResponseMessage> UploadAsync(
        HttpClient client, string? token, Guid kb, byte[] bytes, string fileName, string? title = null, string? partContentType = null) =>
        SendContentAsync(client, HttpMethod.Post, DocsUrl(kb), token, Multipart(bytes, fileName, title, partContentType));

    public static Task<HttpResponseMessage> ReplaceAsync(HttpClient client, string? token, Guid kb, Guid doc, byte[] bytes, string fileName) =>
        SendContentAsync(client, HttpMethod.Post, VersionsUrl(kb, doc), token, Multipart(bytes, fileName));

    public static Task<HttpResponseMessage> RenameAsync(HttpClient client, string? token, Guid kb, Guid doc, string title, string? ifMatch) =>
        SendContentAsync(client, HttpMethod.Patch, DocUrl(kb, doc), token,
            System.Net.Http.Json.JsonContent.Create(new { title }), ifMatch);

    /// <summary>Uploads a document as the given user and returns (document id, current version id, quoted ETag, body).</summary>
    public static async Task<UploadedDocument> UploadOkAsync(
        HttpClient client, string token, Guid kb, byte[] bytes, string fileName, string? title = null)
    {
        var response = await UploadAsync(client, token, kb, bytes, fileName, title);
        Assert.True(response.StatusCode == HttpStatusCode.Created,
            $"upload failed: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        var body = await JsonAsync(response);
        return new UploadedDocument(
            body.GetProperty("id").GetGuid(),
            body.GetProperty("currentVersionId").GetGuid(),
            response.Headers.ETag!.Tag,
            body,
            bytes);
    }

    /// <summary>A KB with an owner, an editor and a viewer.</summary>
    public static async Task<(Guid Kb, TestUser Owner, TestUser Editor, TestUser Viewer)> CreateKbWithMembersAsync(
        ApiFactory factory, HttpClient client)
    {
        var owner = await CreateUserAsync(factory, "owner");
        var editor = await CreateUserAsync(factory, "editor");
        var viewer = await CreateUserAsync(factory, "viewer");
        var (kb, _) = await CreateKbAsync(client, owner.Token, "Docs KB");
        await AddMemberAsync(client, owner.Token, kb, editor.Id, KnowledgeBaseRole.Editor);
        await AddMemberAsync(client, owner.Token, kb, viewer.Id, KnowledgeBaseRole.Viewer);
        return (kb, owner, editor, viewer);
    }

    public static int FileCount(ApiFactory factory) =>
        Directory.Exists(factory.StorageRoot) ? Directory.EnumerateFiles(factory.StorageRoot, "*", SearchOption.AllDirectories).Count() : 0;

    public static async Task<JsonElement> ProblemAsync(HttpResponseMessage response)
    {
        Assert.Contains("problem+json", response.Content.Headers.ContentType?.ToString());
        return await JsonAsync(response);
    }

    /// <summary>A generated stream of <paramref name="length"/> bytes of valid UTF-8 text (no NUL), allocation free.</summary>
    public sealed class RepeatingTextStream(long length, long failAfter = -1) : Stream
    {
        private long _position;

        public long Produced => _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;

        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (failAfter >= 0 && _position >= failAfter)
            {
                throw new IOException("simulated connection loss");
            }

            var remaining = length - _position;
            var n = (int)Math.Min(buffer.Length, Math.Min(remaining, 65536));
            for (var i = 0; i < n; i++)
            {
                buffer[i] = (_position + i) % 80 == 79 ? (byte)'\n' : (byte)'a';
            }

            _position += n;
            return n;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Multipart request whose file part streams from <paramref name="stream"/> (never fully in memory).</summary>
    public static MultipartFormDataContent StreamingMultipart(Stream stream, string fileName)
    {
        var content = new MultipartFormDataContent();
        content.Add(new StreamContent(stream, 64 * 1024), "file", fileName);
        return content;
    }
}

public sealed record UploadedDocument(Guid Id, Guid VersionId, string ETag, JsonElement Body, byte[] Bytes);
