using System.Text;

namespace EnterpriseRag.Infrastructure.Ai;

/// <summary>
/// The streaming counterpart of <see cref="ThinkBlockStripper"/>: the same text comes out when a reply is pushed in pieces as when the whole
/// reply is stripped at once, whatever the split points. A possible partial tag at the end of a piece is held back until the next piece
/// decides it; whitespace at the start of the visible text and at its end is dropped (whitespace in between is kept, even across a block);
/// text after an unclosed block yields nothing. Not thread-safe; one instance per stream.
/// </summary>
public sealed class StreamingThinkStripper
{
    private const string Open = "<think>";
    private const string Close = "</think>";

    private readonly StringBuilder _pending = new();
    private readonly StringBuilder _heldWhitespace = new();
    private bool _inBlock;
    private bool _started;

    public string Push(string piece)
    {
        ArgumentNullException.ThrowIfNull(piece);
        _pending.Append(piece);
        var output = new StringBuilder();
        while (_pending.Length > 0)
        {
            var text = _pending.ToString();
            if (!_inBlock)
            {
                var start = text.IndexOf(Open, StringComparison.OrdinalIgnoreCase);
                if (start >= 0)
                {
                    Emit(text.AsSpan(0, start), output);
                    Reset(text[(start + Open.Length)..]);
                    _inBlock = true;
                    continue;
                }

                var hold = PartialTagLength(text, Open);
                Emit(text.AsSpan(0, text.Length - hold), output);
                Reset(text[^hold..]);
                break;
            }

            var end = text.IndexOf(Close, StringComparison.OrdinalIgnoreCase);
            if (end >= 0)
            {
                Reset(text[(end + Close.Length)..]);
                _inBlock = false;
                continue;
            }

            var keep = PartialTagLength(text, Close);
            Reset(keep == 0 ? string.Empty : text[^keep..]);
            break;
        }

        return output.ToString();
    }

    /// <summary>The stream ended: a half-written opening tag outside a block was ordinary text after all. Trailing whitespace is dropped.</summary>
    public string Complete()
    {
        var output = new StringBuilder();
        if (!_inBlock && _pending.Length > 0)
        {
            Emit(_pending.ToString(), output);
        }

        _pending.Clear();
        _heldWhitespace.Clear();
        return output.ToString();
    }

    private void Reset(string remainder)
    {
        _pending.Clear();
        _pending.Append(remainder);
    }

    private void Emit(ReadOnlySpan<char> text, StringBuilder output)
    {
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                if (_started)
                {
                    _heldWhitespace.Append(c); // only shown if visible text follows it
                }

                continue;
            }

            _started = true;
            output.Append(_heldWhitespace).Append(c);
            _heldWhitespace.Clear();
        }
    }

    /// <summary>Length of the longest proper prefix of <paramref name="tag"/> that <paramref name="text"/> ends with (0 when none).</summary>
    private static int PartialTagLength(string text, string tag)
    {
        for (var length = Math.Min(tag.Length - 1, text.Length); length > 0; length--)
        {
            if (text.AsSpan(text.Length - length).Equals(tag.AsSpan(0, length), StringComparison.OrdinalIgnoreCase))
            {
                return length;
            }
        }

        return 0;
    }
}
