using System.Text;

namespace EnterpriseRag.Application.Documents;

/// <param name="Name">Display-safe file name (1-255 UTF-16 code units).</param>
/// <param name="Extension">Lower-case extension without the dot (text after the last dot), or empty.</param>
public sealed record SanitizedFileName(string Name, string Extension);

/// <summary>
/// Turns an arbitrary client-supplied file name into a display-safe one. The result is used for display and the
/// download <c>Content-Disposition</c> only — never for storage keys or paths.
/// </summary>
public static class FileNameSanitizer
{
    public const int MaxLength = 255;
    public const string FallbackName = "document";

    // An "extension" longer than this is treated as part of the name when capping the length.
    private const int MaxKeptExtensionLength = 16;

    /// <summary>
    /// Keeps only the last path segment (split on <c>/</c> and <c>\</c>); removes control characters (C0, C1, DEL),
    /// bidi/format characters (U+200B-U+200F, U+202A-U+202E, U+2066-U+2069, U+FEFF) and unpaired surrogates; collapses
    /// whitespace runs to one space; trims whitespace and trailing dots/spaces; caps the length at 255 keeping the
    /// extension. An empty (or dots-only) result becomes <c>document</c> (+ <c>.</c><paramref name="fallbackExtension"/>).
    /// </summary>
    public static SanitizedFileName Sanitize(string? fileName, string? fallbackExtension = null)
    {
        var raw = fileName ?? string.Empty;
        var lastSeparator = raw.LastIndexOfAny(['/', '\\']);
        var segment = lastSeparator >= 0 ? raw[(lastSeparator + 1)..] : raw;

        var builder = new StringBuilder(segment.Length);
        var pendingSpace = false;
        for (var i = 0; i < segment.Length; i++)
        {
            var c = segment[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < segment.Length && char.IsLowSurrogate(segment[i + 1]))
                {
                    AppendPendingSpace(builder, ref pendingSpace);
                    builder.Append(c).Append(segment[i + 1]);
                    i++;
                }

                continue;
            }

            if (char.IsLowSurrogate(c) || char.IsControl(c) || IsBidiOrFormat(c))
            {
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            AppendPendingSpace(builder, ref pendingSpace);
            builder.Append(c);
        }

        var name = builder.ToString().TrimEnd('.', ' ').Trim();
        if (name.Length > MaxLength)
        {
            name = Cap(name);
        }

        if (name.Length == 0 || name.All(ch => ch is '.' or ' '))
        {
            var ext = string.IsNullOrEmpty(fallbackExtension) ? string.Empty : fallbackExtension.ToLowerInvariant();
            return new SanitizedFileName(ext.Length == 0 ? FallbackName : FallbackName + "." + ext, ext);
        }

        return new SanitizedFileName(name, ExtensionOf(name));
    }

    /// <summary>The name without its extension (the whole name when there is none or it starts with the only dot).</summary>
    public static string WithoutExtension(string name)
    {
        var dot = name.LastIndexOf('.');
        return dot > 0 ? name[..dot].TrimEnd() : name;
    }

    private static void AppendPendingSpace(StringBuilder builder, ref bool pendingSpace)
    {
        if (pendingSpace)
        {
            builder.Append(' ');
            pendingSpace = false;
        }
    }

    private static bool IsBidiOrFormat(char c) =>
        c is (>= '​' and <= '‏') or (>= '‪' and <= '‮') or (>= '⁦' and <= '⁩') or '﻿';

    private static string ExtensionOf(string name)
    {
        var dot = name.LastIndexOf('.');
        return dot >= 0 && dot < name.Length - 1 ? name[(dot + 1)..].ToLowerInvariant() : string.Empty;
    }

    private static string Cap(string name)
    {
        var dot = name.LastIndexOf('.');
        var extension = dot > 0 && name.Length - dot <= MaxKeptExtensionLength + 1 ? name[dot..] : string.Empty;
        var stemLength = MaxLength - extension.Length;
        if (char.IsHighSurrogate(name[stemLength - 1]))
        {
            stemLength--; // never split a surrogate pair
        }

        var stem = name[..stemLength].TrimEnd('.', ' ');
        return stem + extension;
    }
}
