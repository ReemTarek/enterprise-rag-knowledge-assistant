using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Tests.Fakes;

namespace EnterpriseRag.Application.Tests.Ai;

public sealed class AiFakesTests
{
    [Fact]
    public async Task FakeEmbedding_IsDeterministic_UnitLength_AndHasConfiguredDimensions()
    {
        var fake = new FakeEmbeddingService(dimensions: 64);

        var a = (await fake.EmbedAsync(["Annual leave policy"], EmbeddingPurpose.Document, CancellationToken.None))[0];
        var b = (await fake.EmbedAsync(["annual LEAVE policy"], EmbeddingPurpose.Query, CancellationToken.None))[0];

        Assert.Equal(64, a.Length);
        Assert.Equal(a, b);
        Assert.Equal(1f, FakeEmbeddingService.Cosine(a, a), 3);
    }

    [Fact]
    public void FakeEmbedding_CosineReflectsWordOverlap()
    {
        var fake = new FakeEmbeddingService();
        var query = fake.Embed("how many vacation days");

        var close = FakeEmbeddingService.Cosine(query, fake.Embed("vacation days per year"));
        var far = FakeEmbeddingService.Cosine(query, fake.Embed("server backup schedule"));

        Assert.True(close > far + 0.2f, $"close {close} far {far}");
        Assert.Equal(0f, far, 3);
    }

    [Fact]
    public void FakeEmbedding_EmptyOrArabicOrGermanText_DoesNotThrow()
    {
        var fake = new FakeEmbeddingService();

        Assert.All(new[] { string.Empty, "   ", "مرحبا بالعالم", "Straße Übergrößenträger" }, t => Assert.Equal(1024, fake.Embed(t).Length));
        Assert.True(FakeEmbeddingService.Cosine(fake.Embed("مرحبا"), fake.Embed("مرحبا")) > 0.99f);
    }

    [Fact]
    public async Task FakeEmbedding_FailWith_ThrowsAndCountsCall()
    {
        var fake = new FakeEmbeddingService { FailWith = new InvalidOperationException("down") };

        await Assert.ThrowsAsync<InvalidOperationException>(() => fake.EmbedAsync(["x"], EmbeddingPurpose.Query, CancellationToken.None));

        Assert.Equal(1, fake.CallCount);
        Assert.Equal(0, fake.TextCount);
    }

    [Fact]
    public async Task ScriptedChat_ReturnsQueuedRepliesInOrder_AndRecordsRequests()
    {
        var chat = new ScriptedChatService().Enqueue("one", "two");
        var request = new ChatCompletionRequest([new PromptMessage(PromptRole.User, "q")]);

        Assert.Equal("one", (await chat.CompleteAsync(request, CancellationToken.None)).Text);
        Assert.Equal("two", (await chat.CompleteAsync(request, CancellationToken.None)).Text);
        Assert.Equal(2, chat.CallCount);
        Assert.Equal(2, chat.Requests.Count);
        await Assert.ThrowsAsync<InvalidOperationException>(() => chat.CompleteAsync(request, CancellationToken.None));
    }

    [Fact]
    public async Task ScriptedChat_Handler_ComputesReplyFromRequest()
    {
        var chat = new ScriptedChatService { Handler = r => "echo:" + r.Messages[0].Content };

        var result = await chat.CompleteAsync(new ChatCompletionRequest([new PromptMessage(PromptRole.User, "hi")]), CancellationToken.None);

        Assert.Equal("echo:hi", result.Text);
    }
}
