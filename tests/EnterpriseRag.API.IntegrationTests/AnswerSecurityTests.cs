using System.Net;
using EnterpriseRag.API.IntegrationTests.Support;
using EnterpriseRag.Application.Common;
using Microsoft.EntityFrameworkCore;
using static EnterpriseRag.API.IntegrationTests.Support.KnowledgeBaseApi;

namespace EnterpriseRag.API.IntegrationTests;

/// <summary>
/// Nothing a user or a document says reaches a log record, an audit entry or an error body: the question, the model's answer, chunk
/// text, document titles and file names. Every request below carries unique marker strings; the host's Serilog events (all levels, all
/// categories, with properties and exceptions) and the audit table are scanned for them after a success, an "insufficient" answer, a
/// 404, a 400, a 429 and a 503.
/// </summary>
[Collection(ApiDatabaseCollection.Name)]
public sealed class AnswerSecurityTests(ApiDatabaseFixture db) : IAsyncLifetime
{
    private const string QuestionMarker = "QMARKERzx9k";
    private const string AnswerMarker = "AMARKERzx9k";
    private const string ChunkMarker = "CMARKERzx9k";
    private const string TitleMarker = "TMARKERzx9k";
    private const string FileMarker = "FMARKERzx9k";

    private static readonly string[] Markers = [QuestionMarker, AnswerMarker, ChunkMarker, TitleMarker, FileMarker];

    private AnswerWorld _world = null!;
    private TestUser _owner = null!;
    private TestUser _stranger = null!;
    private Guid _kb;
    private DateTime _startedAt;

    public async Task InitializeAsync()
    {
        _world = AnswerWorld.Create(db, new Dictionary<string, string?> { ["RateLimit:AnswerPermitsPerMinute"] = "8" });
        _owner = await CreateUserAsync(_world.Factory, "owner");
        _stranger = await CreateUserAsync(_world.Factory, "stranger");
        (_kb, _) = await CreateKbAsync(_world.Client, _owner.Token, "Secrets");
        // The document itself (title, file name, text) is part of the setup: its upload and indexing are scanned too.
        _startedAt = DateTime.UtcNow.AddSeconds(-1);
        await _world.AddDocumentAsync(_owner.Token, _kb, TitleMarker + " handbook", FileMarker + ".txt",
            $"Employees get 25 vacation days per year {ChunkMarker} and every vacation day counts.");
    }

    public async Task DisposeAsync() => await _world.DisposeAsync();

    private async Task AssertNothingLeakedAsync(string where)
    {
        foreach (var line in _world.Logs.Lines)
        {
            foreach (var marker in Markers)
            {
                Assert.False(line.Contains(marker, StringComparison.Ordinal), $"{where}: a log record contains {marker}: {line[..Math.Min(line.Length, 300)]}");
            }
        }

        var audit = await ApiDatabaseFixture.WithDbAsync(_world.Factory, context =>
            context.AuditLogs.AsNoTracking().Where(a => a.OccurredAt >= _startedAt)
                .Select(a => a.Action + "|" + a.TargetType + "|" + a.TargetId + "|" + a.DetailsJson + "|" + a.ActorId).ToListAsync());
        Assert.NotEmpty(audit);
        foreach (var entry in audit)
        {
            foreach (var marker in Markers)
            {
                Assert.DoesNotContain(marker, entry);
            }
        }
    }

    [Fact]
    public async Task Answer_Success_LogsAndAuditNeverContainTheQuestionAnswerChunkTitleOrFileName()
    {
        _world.Chat.Enqueue($"You get 25 days {AnswerMarker} [1].");

        var response = await _world.AskAsync(_owner.Token, _kb, $"How many vacation days {QuestionMarker} per year?");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.Contains(AnswerMarker, raw); // the client gets the answer; nobody else does
        Assert.Contains(TitleMarker, raw);
        await AssertNothingLeakedAsync("success");
        Assert.Equal(1, _world.Chat.CallCount);
    }

    [Fact]
    public async Task Answer_Success_AuditHoldsIdsAndCountsOnly()
    {
        _world.Chat.Enqueue("Yes [1].");
        await _world.AskAsync(_owner.Token, _kb, $"vacation days {QuestionMarker}");

        var details = await ApiDatabaseFixture.WithDbAsync(_world.Factory, context =>
            context.AuditLogs.AsNoTracking().Where(a => a.Action == "rag.answer.produced" && a.TargetId == _kb.ToString())
                .OrderByDescending(a => a.OccurredAt).Select(a => a.DetailsJson).FirstAsync());
        Assert.Contains("\"Chunks\":1", details);
        Assert.Contains("\"Citations\":1", details);
        Assert.Contains("\"Insufficient\":false", details);
        var asked = await ApiDatabaseFixture.WithDbAsync(_world.Factory, context =>
            context.AuditLogs.AsNoTracking().Where(a => a.Action == "rag.question.asked").OrderByDescending(a => a.OccurredAt).Select(a => a.DetailsJson).FirstAsync());
        Assert.Contains("\"QuestionLength\":", asked);
    }

    [Fact]
    public async Task Answer_Insufficient_LeaksNothing()
    {
        var response = await _world.AskAsync(_owner.Token, _kb, $"zebra {QuestionMarker} submarine xylophone");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True((await JsonAsync(response)).GetProperty("insufficientInformation").GetBoolean());
        await AssertNothingLeakedAsync("insufficient");
    }

    [Fact]
    public async Task Answer_NotFound_LeaksNothing()
    {
        var response = await _world.AskAsync(_stranger.Token, _kb, $"vacation {QuestionMarker}");
        var unknown = await _world.AskAsync(_stranger.Token, Guid.NewGuid(), $"vacation {QuestionMarker}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.DoesNotContain(QuestionMarker, await response.Content.ReadAsStringAsync());
        await AssertNothingLeakedAsync("404");
    }

    [Fact]
    public async Task Answer_BadRequest_LeaksNothing()
    {
        var tooLong = await _world.AskAsync(_owner.Token, _kb, QuestionMarker + new string('x', 2100));
        var malformed = await _world.AskRawAsync(_owner.Token, _kb, "{\"question\": \"" + QuestionMarker + "\"");

        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.DoesNotContain(QuestionMarker, await tooLong.Content.ReadAsStringAsync());
        Assert.DoesNotContain(QuestionMarker, await malformed.Content.ReadAsStringAsync());
        await AssertNothingLeakedAsync("400");
    }

    [Fact]
    public async Task Answer_TooManyRequests_LeaksNothing()
    {
        HttpResponseMessage? limited = null;
        for (var i = 0; i < 12 && limited is null; i++)
        {
            var response = await _world.AskAsync(_owner.Token, _kb, $"zebra {QuestionMarker} submarine");
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                limited = response;
            }
        }

        Assert.NotNull(limited);
        Assert.DoesNotContain(QuestionMarker, await limited.Content.ReadAsStringAsync());
        await AssertNothingLeakedAsync("429");
    }

    [Fact]
    public async Task Answer_DependencyFailure_LeaksNothing_EvenWhenTheExceptionCarriesText()
    {
        // An adapter must never put text into an exception; this proves the host does not log or return one even if it did.
        _world.Chat.FailWith = new DependencyUnavailableException("chat_unavailable", new InvalidOperationException($"{QuestionMarker} {ChunkMarker} {AnswerMarker}"));

        var response = await _world.AskAsync(_owner.Token, _kb, $"How many vacation days {QuestionMarker}?");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var raw = await response.Content.ReadAsStringAsync();
        foreach (var marker in Markers)
        {
            Assert.DoesNotContain(marker, raw);
        }

        await AssertNothingLeakedAsync("503");
    }
}
