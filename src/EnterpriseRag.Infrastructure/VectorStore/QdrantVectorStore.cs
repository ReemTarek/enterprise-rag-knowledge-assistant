using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Shared.Options;
using Microsoft.Extensions.Logging;

namespace EnterpriseRag.Infrastructure.VectorStore;

/// <summary>
/// <see cref="IVectorStore"/> over the Qdrant REST API (<c>System.Text.Json</c>, no client package). Writes use
/// <c>wait=true</c> so they are searchable when the call returns. It never logs or throws request or response bodies,
/// vectors, chunk text or addresses: only operation names, status codes and stable codes.
/// </summary>
public sealed class QdrantVectorStore(HttpClient http, QdrantOptions options, ILogger<QdrantVectorStore> logger) : IVectorStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly (string Field, string Schema)[] PayloadIndexes =
    [
        ("knowledgeBaseId", "uuid"),
        ("documentId", "uuid"),
        ("versionId", "uuid"),
        ("isActive", "bool"),
    ];

    private sealed record Reply(int Status, JsonDocument? Body) : IDisposable
    {
        public bool Ok => Status is >= 200 and < 300;

        public void Dispose() => Body?.Dispose();
    }

    public async Task EnsureCollectionAsync(string collection, int dimensions, CancellationToken ct)
    {
        VectorCollectionName.Validate(collection);
        var info = await GetCollectionAsync(collection, ct);
        if (info is null)
        {
            using var created = await SendAsync(
                "create_collection",
                HttpMethod.Put,
                CollectionPath(collection),
                new Dictionary<string, object?> { ["vectors"] = new Dictionary<string, object?> { ["size"] = dimensions, ["distance"] = "Cosine" } },
                ct);
            if (created.Status == (int)HttpStatusCode.Conflict)
            {
                info = await GetCollectionAsync(collection, ct); // created concurrently by another caller
            }
            else
            {
                Expect(created, "create_collection");
            }
        }

        if (info is not null
            && (info.Dimensions != dimensions || !string.Equals(info.Distance, "Cosine", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("vector_collection_mismatch");
        }

        foreach (var (field, schema) in PayloadIndexes)
        {
            using var index = await SendAsync(
                "create_payload_index",
                HttpMethod.Put,
                CollectionPath(collection) + "/index?wait=true",
                new Dictionary<string, object?> { ["field_name"] = field, ["field_schema"] = schema },
                ct);
            Expect(index, "create_payload_index");
        }
    }

    public async Task<VectorCollectionInfo?> GetCollectionAsync(string collection, CancellationToken ct)
    {
        VectorCollectionName.Validate(collection);
        using var reply = await SendAsync("get_collection", HttpMethod.Get, CollectionPath(collection), null, ct);
        if (reply.Status == (int)HttpStatusCode.NotFound)
        {
            return null;
        }

        Expect(reply, "get_collection");
        var vectors = Member(reply.Body!.RootElement, "result", "config", "params", "vectors");
        if (vectors is not { ValueKind: JsonValueKind.Object } v || !v.TryGetProperty("size", out var size) || !v.TryGetProperty("distance", out var distance))
        {
            throw new InvalidOperationException("vector_collection_mismatch"); // named or unexpected vector layout: not ours
        }

        // points_count of the collection info: no whole-collection scan (this runs about once a minute in the worker loop).
        // Qdrant documents it as approximate while segments optimize; nothing in the product depends on its exactness (CountByVersion is exact).
        var count = Member(reply.Body!.RootElement, "result", "points_count") is { ValueKind: JsonValueKind.Number } pc && pc.TryGetInt64(out var n) ? n : 0L;
        return new VectorCollectionInfo(size.GetInt32(), distance.GetString() ?? string.Empty, count);
    }

    public async Task UpsertAsync(string collection, IReadOnlyList<VectorPoint> points, CancellationToken ct)
    {
        VectorCollectionName.Validate(collection);
        ArgumentNullException.ThrowIfNull(points);
        if (points.Count == 0)
        {
            return;
        }

        var body = new Dictionary<string, object?>
        {
            ["points"] = points.Select(p => new Dictionary<string, object?>
            {
                ["id"] = p.Id,
                ["vector"] = p.Vector,
                ["payload"] = p.Payload,
            }).ToList(),
        };
        using var reply = await SendAsync("upsert", HttpMethod.Put, CollectionPath(collection) + "/points?wait=true", body, ct);
        ExpectCollection(reply, "upsert");
    }

    public async Task<IReadOnlyList<VectorHit>> SearchAsync(
        string collection, float[] vector, VectorSearchFilter filter, int limit, float scoreThreshold, CancellationToken ct)
    {
        VectorCollectionName.Validate(collection);
        ArgumentNullException.ThrowIfNull(vector);
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(filter.KnowledgeBaseIds);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        if (!float.IsFinite(scoreThreshold))
        {
            throw new ArgumentOutOfRangeException(nameof(scoreThreshold), "The score threshold must be a finite number.");
        }

        if (filter.KnowledgeBaseIds.Count == 0)
        {
            return []; // an empty readable list means nothing is readable, never "no filter": send no request at all
        }

        var allowed = filter.KnowledgeBaseIds.ToHashSet();

        var must = new List<object>
        {
            new Dictionary<string, object?>
            {
                ["key"] = "knowledgeBaseId",
                ["match"] = new Dictionary<string, object?> { ["any"] = filter.KnowledgeBaseIds.Select(id => id.ToString()).ToArray() },
            },
        };
        if (filter.OnlyActive)
        {
            must.Add(Match("isActive", true));
        }

        var body = new Dictionary<string, object?>
        {
            ["query"] = vector,
            ["filter"] = new Dictionary<string, object?> { ["must"] = must },
            ["limit"] = limit,
            ["score_threshold"] = scoreThreshold,
            ["with_payload"] = true,
        };
        using var reply = await SendAsync("search", HttpMethod.Post, CollectionPath(collection) + "/points/query", body, ct);
        ExpectCollection(reply, "search");

        var hits = new List<VectorHit>();
        if (Member(reply.Body!.RootElement, "result", "points") is { ValueKind: JsonValueKind.Array } points)
        {
            foreach (var point in points.EnumerateArray())
            {
                try
                {
                    var payload = point.GetProperty("payload").Deserialize<ChunkPayload>(Json)
                        ?? throw new InvalidOperationException("vector_store_response_invalid");
                    // Defence in depth: the server filters, but a hit outside the caller's scope is dropped here too.
                    if (!allowed.Contains(payload.KnowledgeBaseId) || (filter.OnlyActive && !payload.IsActive))
                    {
                        logger.LogWarning("Qdrant returned a hit outside the search filter; dropped");
                        continue;
                    }

                    hits.Add(new VectorHit(point.GetProperty("id").GetGuid(), point.GetProperty("score").GetSingle(), payload));
                }
                catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
                {
                    throw new InvalidOperationException("vector_store_response_invalid");
                }
            }
        }

        return hits;
    }

    public async Task SetActiveAsync(string collection, Guid versionId, bool isActive, CancellationToken ct)
    {
        VectorCollectionName.Validate(collection);
        var body = new Dictionary<string, object?>
        {
            ["payload"] = new Dictionary<string, object?> { ["isActive"] = isActive },
            ["filter"] = new Dictionary<string, object?> { ["must"] = new[] { Match("versionId", versionId.ToString()) } },
        };
        using var reply = await SendAsync("set_payload", HttpMethod.Post, CollectionPath(collection) + "/points/payload?wait=true", body, ct);
        ExpectCollection(reply, "set_payload");
    }

    public Task<long> CountByVersionAsync(string collection, Guid versionId, CancellationToken ct)
    {
        VectorCollectionName.Validate(collection);
        return CountAsync(collection, Match("versionId", versionId.ToString()), ct);
    }

    public Task DeleteByVersionAsync(string collection, Guid versionId, CancellationToken ct)
    {
        VectorCollectionName.Validate(collection);
        return DeleteByFilterAsync(collection, Match("versionId", versionId.ToString()), ct);
    }

    public Task DeleteByDocumentAsync(string collection, Guid documentId, CancellationToken ct)
    {
        VectorCollectionName.Validate(collection);
        return DeleteByFilterAsync(collection, Match("documentId", documentId.ToString()), ct);
    }

    public async Task DeleteCollectionAsync(string collection, CancellationToken ct)
    {
        VectorCollectionName.Validate(collection);
        using var reply = await SendAsync("delete_collection", HttpMethod.Delete, CollectionPath(collection), null, ct);
        if (reply.Status != (int)HttpStatusCode.NotFound)
        {
            Expect(reply, "delete_collection");
        }
    }

    private async Task DeleteByFilterAsync(string collection, object condition, CancellationToken ct)
    {
        var body = new Dictionary<string, object?> { ["filter"] = new Dictionary<string, object?> { ["must"] = new[] { condition } } };
        using var reply = await SendAsync("delete_points", HttpMethod.Post, CollectionPath(collection) + "/points/delete?wait=true", body, ct);
        if (reply.Status != (int)HttpStatusCode.NotFound)
        {
            Expect(reply, "delete_points");
        }
    }

    private async Task<long> CountAsync(string collection, object? condition, CancellationToken ct)
    {
        var body = new Dictionary<string, object?> { ["exact"] = true };
        if (condition is not null)
        {
            body["filter"] = new Dictionary<string, object?> { ["must"] = new[] { condition } };
        }

        using var reply = await SendAsync("count", HttpMethod.Post, CollectionPath(collection) + "/points/count", body, ct);
        if (reply.Status == (int)HttpStatusCode.NotFound)
        {
            return 0;
        }

        Expect(reply, "count");
        return Member(reply.Body!.RootElement, "result", "count") is { ValueKind: JsonValueKind.Number } count
            ? count.GetInt64()
            : throw new InvalidOperationException("vector_store_response_invalid");
    }

    private static Dictionary<string, object?> Match(string key, object value) =>
        new() { ["key"] = key, ["match"] = new Dictionary<string, object?> { ["value"] = value } };

    private static string CollectionPath(string collection) => "collections/" + Uri.EscapeDataString(collection);

    private static JsonElement? Member(JsonElement root, params string[] path)
    {
        var current = root;
        foreach (var name in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(name, out current))
            {
                return null;
            }
        }

        return current;
    }

    /// <summary>2xx is fine; any other status that reached here (4xx) is a rejected request.</summary>
    private void Expect(Reply reply, string operation)
    {
        if (!reply.Ok)
        {
            logger.LogWarning("Qdrant rejected {Operation} (HTTP {Status})", operation, reply.Status);
            throw new InvalidOperationException("vector_store_rejected");
        }
    }

    /// <summary>Like <see cref="Expect"/>, but 404 means the collection is gone (volume reset or never created).</summary>
    private void ExpectCollection(Reply reply, string operation)
    {
        if (reply.Status == (int)HttpStatusCode.NotFound)
        {
            logger.LogWarning("Qdrant collection missing for {Operation}", operation);
            throw new InvalidOperationException("vector_collection_missing");
        }

        Expect(reply, operation);
    }

    private async Task<Reply> SendAsync(string operation, HttpMethod method, string path, object? body, CancellationToken ct)
    {
        string reason;
        Exception? inner = null;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
            using var request = new HttpRequestMessage(method, path);
            if (body is not null)
            {
                request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body, Json));
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            }

            if (!string.IsNullOrEmpty(options.ApiKey))
            {
                request.Headers.TryAddWithoutValidation("api-key", options.ApiKey);
            }

            using var response = await http.SendAsync(request, cts.Token);
            var status = (int)response.StatusCode;
            if (status >= 500 || status == 429 || status == 408)
            {
                reason = "http_" + status;
            }
            else
            {
                JsonDocument? document = null;
                if (response.IsSuccessStatusCode)
                {
                    try
                    {
                        await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
                        document = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token);
                    }
                    catch (JsonException)
                    {
                        throw new InvalidOperationException("vector_store_response_invalid");
                    }
                }

                return new Reply(status, document);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            reason = "timeout";
        }
        catch (HttpRequestException ex)
        {
            reason = "connection";
            inner = ex;
        }
        catch (IOException ex)
        {
            reason = "connection";
            inner = ex;
        }

        logger.LogWarning("Qdrant {Operation} failed ({Reason})", operation, reason);
        throw new DependencyUnavailableException(FailureReasonCodes.VectorStoreUnavailable, inner);
    }
}
