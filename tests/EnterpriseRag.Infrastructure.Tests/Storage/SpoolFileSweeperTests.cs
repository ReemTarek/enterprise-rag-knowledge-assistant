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

    [Fact]
    public void Sweeper_IgnoresLocalRoot_WhenProviderIsS3()
    {
        var rootOldTmp = Touch(_root, "upload.tmp", Now.AddMinutes(-120));
        var options = new StorageOptions { Provider = "S3", Local = new LocalStorageOptions { RootPath = _root } };

        new SpoolFileSweeper(options, new FakeDateTimeProvider(Now), _temp).Sweep();

        Assert.True(File.Exists(rootOldTmp));
    }
}
