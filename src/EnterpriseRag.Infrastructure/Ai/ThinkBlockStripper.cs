using System.Text;

namespace EnterpriseRag.Infrastructure.Ai;

/// <summary>Removes <c>&lt;think&gt;…&lt;/think&gt;</c> reasoning blocks (closed, repeated or never closed) from a model reply.</summary>
public static class ThinkBlockStripper
{
    private const string Open = "<think>";
    private const string Close = "</think>";

    public static string Strip(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var result = new StringBuilder(text.Length);
        var position = 0;
        while (position < text.Length)
        {
            var start = text.IndexOf(Open, position, StringComparison.OrdinalIgnoreCase);
            if (start < 0)
            {
                result.Append(text, position, text.Length - position);
                break;
            }

            result.Append(text, position, start - position);
            var end = text.IndexOf(Close, start + Open.Length, StringComparison.OrdinalIgnoreCase);
            if (end < 0)
            {
                break; // never closed: everything after the opening tag is reasoning
            }

            position = end + Close.Length;
            if (result.Length == 0)
            {
                while (position < text.Length && char.IsWhiteSpace(text[position]))
                {
                    position++;
                }
            }
        }

        return result.ToString().Trim();
    }
}
