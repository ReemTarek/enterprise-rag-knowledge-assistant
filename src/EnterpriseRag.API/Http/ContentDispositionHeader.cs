using System.Text;

namespace EnterpriseRag.API.Http;

/// <summary>
/// Builds a <c>Content-Disposition: attachment</c> value that cannot be broken out of. The name is untrusted display text
/// (already sanitised by the application, but this class does not rely on it): the quoted <c>filename</c> is an ASCII
/// fallback in which every control character, quote, backslash, percent, semicolon and non-ASCII character becomes
/// <c>_</c>; <c>filename*</c> carries the full name as RFC 5987 / RFC 8187 <c>UTF-8''</c> percent-encoding of every byte
/// outside the <c>attr-char</c> set. The result is pure printable ASCII without CR or LF, so it can neither inject
/// headers nor change the disposition type.
/// </summary>
public static class ContentDispositionHeader
{
    private const string FallbackName = "document";

    public static string Attachment(string? fileName)
    {
        var name = string.IsNullOrWhiteSpace(fileName) ? FallbackName : fileName;
        return $"attachment; filename=\"{AsciiFallback(name)}\"; filename*=UTF-8''{PercentEncode(name)}";
    }

    private static string AsciiFallback(string name)
    {
        var builder = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            builder.Append(c is < ' ' or > '~' or '"' or '\\' or '%' or ';' ? '_' : c);
        }

        return builder.ToString();
    }

    private static string PercentEncode(string name)
    {
        var builder = new StringBuilder(name.Length * 3);
        foreach (var b in Encoding.UTF8.GetBytes(name))
        {
            if (IsAttrChar(b))
            {
                builder.Append((char)b);
            }
            else
            {
                builder.Append('%').Append(b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        return builder.ToString();
    }

    // RFC 8187 attr-char: ALPHA / DIGIT / "!" / "#" / "$" / "&" / "+" / "-" / "." / "^" / "_" / "`" / "|" / "~"
    private static bool IsAttrChar(byte b) =>
        b is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z' or >= (byte)'0' and <= (byte)'9'
            or (byte)'!' or (byte)'#' or (byte)'$' or (byte)'&' or (byte)'+' or (byte)'-' or (byte)'.' or (byte)'^'
            or (byte)'_' or (byte)'`' or (byte)'|' or (byte)'~';
}
