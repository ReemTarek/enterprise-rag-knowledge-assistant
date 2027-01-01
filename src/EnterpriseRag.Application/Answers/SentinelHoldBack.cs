namespace EnterpriseRag.Application.Answers;

public enum HoldBackKind
{
    /// <summary>Still undecided: send nothing yet.</summary>
    Pending,

    /// <summary>Not the sentinel: send <see cref="HoldBackDecision.Text"/> (everything buffered so far, in order).</summary>
    Release,

    /// <summary>The reply is <c>NO_ANSWER</c>: send no token at all.</summary>
    Sentinel,
}

/// <summary><c>ToString</c> is redacted: <see cref="Text"/> is model output.</summary>
public sealed record HoldBackDecision(HoldBackKind Kind, string Text)
{
    public override string ToString() => $"{nameof(HoldBackDecision)} {{ Kind = {Kind}, Length = {Text.Length} }}";
}

/// <summary>
/// Decides from the first characters of a streamed reply whether it is the <c>NO_ANSWER</c> sentinel, so a sentinel never reaches the client
/// as tokens. It buffers while the text, ignoring leading whitespace, could still be the start of the sentinel: Arabic, German and English
/// answers diverge at the first piece and are released at once, with everything buffered in order. Single use per stream; not thread-safe.
/// </summary>
public sealed class SentinelHoldBack
{
    private readonly System.Text.StringBuilder _buffer = new();
    private HoldBackKind? _decided;

    public HoldBackDecision Push(string piece)
    {
        ArgumentNullException.ThrowIfNull(piece);
        switch (_decided)
        {
            case HoldBackKind.Sentinel:
                return new HoldBackDecision(HoldBackKind.Sentinel, string.Empty);
            case HoldBackKind.Release:
                return new HoldBackDecision(HoldBackKind.Release, piece);
        }

        _buffer.Append(piece);
        var text = _buffer.ToString();
        var trimmed = text.AsSpan().TrimStart();
        if (trimmed.IsEmpty)
        {
            return Pending();
        }

        if (trimmed.Length >= AnswerText.Sentinel.Length)
        {
            if (trimmed.StartsWith(AnswerText.Sentinel, StringComparison.Ordinal))
            {
                _decided = HoldBackKind.Sentinel;
                _buffer.Clear();
                return new HoldBackDecision(HoldBackKind.Sentinel, string.Empty);
            }

            return ReleaseBuffered(text);
        }

        return AnswerText.Sentinel.AsSpan().StartsWith(trimmed, StringComparison.Ordinal) ? Pending() : ReleaseBuffered(text);
    }

    /// <summary>The stream ended: whatever is still buffered was never the sentinel (a complete sentinel is decided by <see cref="Push"/>).</summary>
    public HoldBackDecision Complete()
    {
        switch (_decided)
        {
            case HoldBackKind.Sentinel:
                return new HoldBackDecision(HoldBackKind.Sentinel, string.Empty);
            case HoldBackKind.Release:
                return new HoldBackDecision(HoldBackKind.Release, string.Empty);
        }

        return ReleaseBuffered(_buffer.ToString());
    }

    private static HoldBackDecision Pending() => new(HoldBackKind.Pending, string.Empty);

    private HoldBackDecision ReleaseBuffered(string text)
    {
        _decided = HoldBackKind.Release;
        _buffer.Clear();
        return new HoldBackDecision(HoldBackKind.Release, text);
    }
}
