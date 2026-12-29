using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Infrastructure.Storage;

/// <summary>
/// Removes spool files a crashed process left behind (<c>DeleteOnClose</c> only covers a clean exit): <c>rag-*.tmp</c> in
/// the system temp directory and, for Local storage, <c>*.tmp</c> under the storage root, when the last write is older
/// than <see cref="StorageOptions.TempSweepAgeMinutes"/>. Stored objects (no <c>.tmp</c> extension) are never touched.
/// Locked or vanished files are skipped; nothing is thrown and nothing is logged by name.
/// </summary>
public sealed class SpoolFileSweeper(StorageOptions options, IDateTimeProvider clock, string? tempDirectory = null)
{
    /// <summary>Returns the number of files deleted.</summary>
    public int Sweep()
    {
        var cutoff = clock.UtcNow - TimeSpan.FromMinutes(options.TempSweepAgeMinutes);
        var removed = SweepDirectory(tempDirectory ?? Path.GetTempPath(), "rag-*.tmp", SearchOption.TopDirectoryOnly, cutoff);
        if (options.IsLocal && !string.IsNullOrWhiteSpace(options.Local?.RootPath))
        {
            removed += SweepDirectory(options.Local.RootPath, "*.tmp", SearchOption.AllDirectories, cutoff);
        }

        return removed;
    }

    private static int SweepDirectory(string directory, string pattern, SearchOption option, DateTime cutoffUtc)
    {
        var removed = 0;
        try
        {
            if (!Directory.Exists(directory))
            {
                return 0;
            }

            // ReparsePoint: never follow directory symlinks/junctions (or delete through file links) out of the root.
            var enumeration = new EnumerationOptions
            {
                RecurseSubdirectories = option == SearchOption.AllDirectories,
                AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
            };
            foreach (var path in Directory.EnumerateFiles(directory, pattern, enumeration))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(path) < cutoffUtc)
                    {
                        File.Delete(path);
                        removed++;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // locked, in use or already gone: try again at the next sweep
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // the directory itself became unreadable: skip it
        }

        return removed;
    }
}
