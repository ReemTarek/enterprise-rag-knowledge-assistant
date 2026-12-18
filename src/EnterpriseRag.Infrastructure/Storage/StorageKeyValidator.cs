namespace EnterpriseRag.Infrastructure.Storage;

/// <summary>
/// Defence in depth for storage keys. Application only ever generates <c>kb/{guid}/{guid}/{guid}</c> keys; adapters still
/// accept nothing but ASCII letters, digits, <c>_</c>, <c>-</c> and <c>/</c> between non-empty segments. Dots, backslashes,
/// drive colons, percent signs and non-ASCII characters can therefore never appear, so <c>..</c>, absolute paths, alternate
/// data streams and encoded traversal are impossible by construction (no path normalisation needed).
/// </summary>
internal static class StorageKeyValidator
{
    public const int MaxLength = 512;

    private static readonly HashSet<string> WindowsDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Throws <see cref="ArgumentException"/> (never echoing the key) when the key is not acceptable.</summary>
    public static void Validate(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("The storage key must not be empty.", nameof(key));
        }

        if (key.Length > MaxLength)
        {
            throw new ArgumentException("The storage key is too long.", nameof(key));
        }

        var segmentStart = 0;
        for (var i = 0; i <= key.Length; i++)
        {
            if (i < key.Length && key[i] != '/')
            {
                if (!IsAllowed(key[i]))
                {
                    throw new ArgumentException("The storage key contains an unsupported character.", nameof(key));
                }

                continue;
            }

            if (i == segmentStart)
            {
                throw new ArgumentException("The storage key contains an empty segment.", nameof(key));
            }

            if (WindowsDeviceNames.Contains(key.AsSpan(segmentStart, i - segmentStart).ToString()))
            {
                throw new ArgumentException("The storage key contains a reserved segment name.", nameof(key));
            }

            segmentStart = i + 1;
        }
    }

    private static bool IsAllowed(char c) =>
        c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '-';
}
