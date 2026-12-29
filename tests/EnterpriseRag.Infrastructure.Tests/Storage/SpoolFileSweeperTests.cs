using EnterpriseRag.Infrastructure.Storage;
using EnterpriseRag.Infrastructure.Tests.Persistence;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Infrastructure.Tests.Storage;

public sealed class SpoolFileSweeperTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "rag-sweep-temp-" + Guid.NewGuid().ToString("N"));
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rag-sweep-root-" + Guid.NewGuid().ToString("N"));

    public SpoolFileSweeperTests()
    {
        Directory.CreateDirectory(_temp);
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        Directory.Delete(_temp, recursive: true);
        Directory.Delete(_root, recursive: true);
    }

    private SpoolFileSweeper Sweeper(int ageMinutes = 60) => new(
        new StorageOptions { Local = new LocalStorageOptions { RootPath = _root }, TempSweepAgeMinutes = ageMinutes },
        new FakeDateTimeProvider(Now),
        _temp);

    private static string Touch(string dir, string name, DateTime lastWriteUtc, params string[] subPath)
    {
        var folder = Path.Combine([dir, .. subPath]);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);
        File.WriteAllBytes(path, [1, 2, 3]);
        File.SetLastWriteTimeUtc(path, lastWriteUtc);
        return path;
    }

    [Fact]
    public void Sweeper_DeletesOnlyOldRagTmpFiles_AndLeavesRecentAndForeignFiles()
    {
        var oldRag = Touch(_temp, "rag-old.tmp", Now.AddMinutes(-61));
        var newRag = Touch(_temp, "rag-new.tmp", Now.AddMinutes(-5));
        var foreign = Touch(_temp, "other-old.tmp", Now.AddMinutes(-600));
        var ragOtherExt = Touch(_temp, "rag-old.dat", Now.AddMinutes(-600));
        var rootOldTmp = Touch(_root, "upload.tmp", Now.AddMinutes(-120), "ab", "cd");
        var rootNewTmp = Touch(_root, "fresh.tmp", Now.AddMinutes(-1));
        var rootObject = Touch(_root, "object-guid", Now.AddMinutes(-9999), "kb", "doc");

        var removed = Sweeper().Sweep();

        Assert.Equal(2, removed);
        Assert.False(File.Exists(oldRag));
        Assert.True(File.Exists(newRag));
        Assert.True(File.Exists(foreign));
        Assert.True(File.Exists(ragOtherExt));
        Assert.False(File.Exists(rootOldTmp));
        Assert.True(File.Exists(rootNewTmp));
        Assert.True(File.Exists(rootObject));
    }

    [Fact]
    public void Sweeper_DoesNotThrow_WhenFileIsLocked()
    {
        var locked = Touch(_temp, "rag-locked.tmp", Now.AddMinutes(-600));
        var other = Touch(_temp, "rag-other.tmp", Now.AddMinutes(-600));

        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            int removed = -1;
            var ex = Record.Exception(() => removed = Sweeper().Sweep());
            Assert.Null(ex);
            Assert.False(File.Exists(other));
            if (OperatingSystem.IsWindows()) // POSIX allows unlinking an open file
            {
                Assert.True(File.Exists(locked));
                Assert.Equal(1, removed);
            }
        }
    }

    /// <summary>Symlink first; on Windows without the privilege, an NTFS junction (a reparse point that needs none).</summary>
    private static bool TryLinkDirectory(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            if (!OperatingSystem.IsWindows())
            {
                return false;
            }
        }

        var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = System.Diagnostics.Process.Start(psi);
        process?.WaitForExit(10_000);
        return process is { ExitCode: 0 } && Directory.Exists(link);
    }

    [Fact]
    public void Sweeper_DoesNotFollowDirectoryLinks_UnderLocalRoot()
    {
        var outside = Path.Combine(Path.GetTempPath(), "rag-sweep-outside-" + Guid.NewGuid().ToString("N"));
        try
        {
            var victim = Touch(outside, "victim.tmp", Now.AddMinutes(-600));
            var inside = Touch(_root, "inside.tmp", Now.AddMinutes(-600));
            if (!TryLinkDirectory(Path.Combine(_root, "link"), outside))
            {
                return; // the platform or the account may not create links; nothing to assert then
            }

            Sweeper().Sweep();

            Assert.True(File.Exists(victim), "a file reached through a directory symlink must not be deleted");
            Assert.False(File.Exists(inside));
        }
        finally
        {
            if (Directory.Exists(outside))
            {
                Directory.Delete(outside, recursive: true);
            }
        }
    }

    [Fact]
    public void Sweeper_IgnoresLocalRoot_WhenProviderIsS3()
    {
        var rootOldTmp = Touch(_root, "upload.tmp", Now.AddMinutes(-120));
        var options = new StorageOptions { Provider = "S3", Local = new LocalStorageOptions { RootPath = _root } };

        new SpoolFileSweeper(options, new FakeDateTimeProvider(Now), _temp).Sweep();

        Assert.True(File.Exists(rootOldTmp));
    }
}
