using System.Text;
using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;

namespace EnterpriseRag.Application.Tests.Fakes;

/// <summary>
/// Deterministic embedding stand-in: a hashed bag of words, L2-normalised, so the cosine of two vectors reflects how many
/// words the texts share (no model needed). Different <see cref="EmbeddingPurpose"/> values embed identically.
/// </summary>
public sealed class FakeEmbeddingService(int dimensions = 1024, string model = "fake-embedding") : IEmbeddingService
{
    private int _callCount;
    private int _textCount;

    public string Model { get; } = model;

    public int Dimensions { get; } = dimensions;

    /// <summary>When set, every call throws it (after counting the call).</summary>
    public Exception? FailWith { get; set; }

    public int CallCount => Volatile.Read(ref _callCount);

    /// <summary>Total texts embedded across all calls.</summary>
    public int TextCount => Volatile.Read(ref _textCount);

    public List<EmbeddingPurpose> Purposes { get; } = [];

    /// <summary>Runs at the start of every call, before <see cref="FailWith"/> is evaluated (for example to cancel a token mid-run).</summary>
    public Action? OnCall { get; set; }

    public Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> inputs, EmbeddingPurpose purpose, CancellationToken ct)
    {
        Interlocked.Increment(ref _callCount);
        OnCall?.Invoke();
        lock (Purposes)
        {
            Purposes.Add(purpose);
        }

        if (FailWith is not null)
        {
            throw FailWith;
        }

        ct.ThrowIfCancellationRequested();
        Interlocked.Add(ref _textCount, inputs.Count);
        return Task.FromResult<IReadOnlyList<float[]>>(inputs.Select(Embed).ToList());
    }

    public float[] Embed(string text)
    {
        var vector = new float[Dimensions];
        foreach (var word in Words(text))
        {
            vector[(int)(Fnv1A(word) % (uint)Dimensions)] += 1f;
        }

        var norm = MathF.Sqrt(vector.Sum(x => x * x));
        if (norm > 0f)
        {
            for (var i = 0; i < vector.Length; i++)
            {
                vector[i] /= norm;
            }
        }

        return vector;
    }

    public static float Cosine(float[] a, float[] b)
    {
        var dot = 0f;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
        }

        return dot; // vectors are already unit length
    }

    private static IEnumerable<string> Words(string text)
    {
        var word = new StringBuilder();
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch))
            {
                word.Append(char.ToLowerInvariant(ch));
            }
            else if (word.Length > 0)
            {
                yield return word.ToString();
                word.Clear();
            }
        }

        if (word.Length > 0)
        {
            yield return word.ToString();
        }
    }

    private static uint Fnv1A(string text)
    {
        var hash = 2166136261u;
        foreach (var ch in text)
        {
            hash = (hash ^ ch) * 16777619u;
        }

        return hash;
    }
}

/// <summary>
/// Scripted chat model: replies are taken from a queue, or computed by <see cref="Handler"/> when set. Every request is
/// recorded so tests can assert what reached the model (and that nothing did when it must not be called).
/// </summary>
public sealed class ScriptedChatService : IChatCompletionService
{
    private readonly Queue<string> _replies = new();
    private int _callCount;
    private int _opened;
    private int _disposed;
    private readonly Queue<string[]> _streamPieces = new();

    public Func<ChatCompletionRequest, string>? Handler { get; set; }

    public Exception? FailWith { get; set; }

    public int CallCount => Volatile.Read(ref _callCount);

    public List<ChatCompletionRequest> Requests { get; } = [];

    public ScriptedChatService Enqueue(params string[] replies)
    {
        foreach (var reply in replies)
        {
            _replies.Enqueue(reply);
        }

        return this;
    }

    /// <summary>Streams opened / disposed through <see cref="OpenStreamAsync"/> (the slot is held between the two).</summary>
    public int OpenedStreams => Volatile.Read(ref _opened);

    public int DisposedStreams => Volatile.Read(ref _disposed);

    /// <summary>Pauses every stream after its first piece until set (to cancel or dispose mid-stream).</summary>
    public TaskCompletionSource? Gate { get; set; }

    /// <summary>When set, a stream throws this after that many pieces (0 = before the first piece).</summary>
    public int? FailAfterPieces { get; set; }

    /// <summary>Scripted pieces for the next streams (one array per stream); otherwise the scripted reply in 3-character pieces.</summary>
    public ScriptedChatService EnqueueStream(params string[] pieces)
    {
        _streamPieces.Enqueue(pieces);
        return this;
    }

    public Task<IChatStream> OpenStreamAsync(ChatCompletionRequest request, CancellationToken ct)
    {
        Interlocked.Increment(ref _callCount);
        lock (Requests)
        {
            Requests.Add(request);
        }

        if (FailWith is ServiceBusyException)
        {
            throw FailWith;
        }

        ct.ThrowIfCancellationRequested();
        string[] pieces;
        if (_streamPieces.Count > 0)
        {
            pieces = _streamPieces.Dequeue();
        }
        else
        {
            var text = Handler is not null
                ? Handler(request)
                : _replies.Count > 0
                    ? _replies.Dequeue()
                    : throw new InvalidOperationException("ScriptedChatService has no scripted reply left.");
            pieces = Enumerable.Range(0, (text.Length + 2) / 3).Select(i => text.Substring(i * 3, Math.Min(3, text.Length - (i * 3)))).ToArray();
        }

        Interlocked.Increment(ref _opened);
        return Task.FromResult<IChatStream>(new ScriptedStream(this, pieces, FailWith is ServiceBusyException ? null : FailWith));
    }

    private sealed class ScriptedStream(ScriptedChatService owner, string[] pieces, Exception? failWith) : IChatStream
    {
        private int _isDisposed;

        public async IAsyncEnumerable<string> ReadAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            var index = 0;
            if (failWith is not null && (owner.FailAfterPieces ?? 0) == 0)
            {
                throw failWith;
            }

            foreach (var piece in pieces)
            {
                ct.ThrowIfCancellationRequested();
                if (index == 1 && owner.Gate is { } gate)
                {
                    await gate.Task.WaitAsync(ct);
                }

                yield return piece;
                index++;
                if (failWith is not null && owner.FailAfterPieces == index)
                {
                    throw failWith;
                }
            }

            await Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _isDisposed, 1) == 0)
            {
                Interlocked.Increment(ref owner._disposed);
            }

            return ValueTask.CompletedTask;
        }
    }

    public Task<ChatCompletionResult> CompleteAsync(ChatCompletionRequest request, CancellationToken ct)
    {
        Interlocked.Increment(ref _callCount);
        lock (Requests)
        {
            Requests.Add(request);
        }

        if (FailWith is not null)
        {
            throw FailWith;
        }

        ct.ThrowIfCancellationRequested();
        var text = Handler is not null
            ? Handler(request)
            : _replies.Count > 0
                ? _replies.Dequeue()
                : throw new InvalidOperationException("ScriptedChatService has no scripted reply left.");
        return Task.FromResult(new ChatCompletionResult(text));
    }
}
