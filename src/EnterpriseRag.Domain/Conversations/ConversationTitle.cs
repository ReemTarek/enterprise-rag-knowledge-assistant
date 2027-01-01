using System.Text;

namespace EnterpriseRag.Domain.Conversations;

/// <summary>Derives the title of a conversation from its first question: no model call, no ellipsis, whole words where there are any.</summary>
public static class ConversationTitle
{
    /// <summary>
    /// Collapses runs of whitespace into one space and trims. Up to <see cref="Conversation.DerivedTitleLength"/> characters the text is
    /// unchanged; beyond that it is cut at the last whitespace within that length (a word that ends exactly at the limit is kept), and
    /// only when there is no whitespace at all does it cut hard, never between the two halves of a surrogate pair.
    /// </summary>
    public static string Derive(string question)
    {
        ArgumentNullException.ThrowIfNull(question);
        var collapsed = Collapse(question);
        const int limit = Conversation.DerivedTitleLength;
        if (collapsed.Length <= limit)
        {
            return collapsed;
        }

        var space = collapsed.LastIndexOf(' ', limit); // a space at index 'limit' means the first 'limit' characters end on a word
        if (space > 0)
        {
            return collapsed[..space];
        }

        var cut = limit;
        if (char.IsHighSurrogate(collapsed[cut - 1]) && char.IsLowSurrogate(collapsed[cut]))
        {
            cut--;
        }

        return collapsed[..cut];
    }

    private static string Collapse(string text)
    {
        var builder = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(c);
        }

        return builder.ToString();
    }
}
