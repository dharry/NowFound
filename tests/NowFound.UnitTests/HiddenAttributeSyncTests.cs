using Microsoft.EntityFrameworkCore;
using NowFound.Application.Indexing;
using NowFound.Infrastructure.Data;
using NowFound.Infrastructure.Indexing;

namespace NowFound.UnitTests;

/// <summary>親フォルダの更新日時が変わらないまま、子フォルダの隠し属性だけが変わった場合も、差分更新が全体収集と同じ結果になる。</summary>
public sealed class HiddenAttributeSyncTests : IAsyncLifetime
{
    private static readonly DateTime Old = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"nowfound-hidden-{Guid.NewGuid():N}");
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"nowfound-hiddendb-{Guid.NewGuid():N}.db");
    private FilesDbContext _db = null!;

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(_root, "parent", "child"));
        File.WriteAllText(Path.Combine(_root, "parent", "child", "sample.txt"), "x");
        File.WriteAllText(Path.Combine(_root, "parent", "a.txt"), "x");
        File.WriteAllText(Path.Combine(_root, "b.txt"), "x");
        PinTimes();
        _db = new FilesDbContext(new DbContextOptionsBuilder<FilesDbContext>()
            .UseSqlite($"Data Source={_dbPath}")
            .AddInterceptors(new SqlitePragmaInterceptor())
            .Options);
        await _db.Database.MigrateAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _db.DisposeAsync();
        var child = Path.Combine(_root, "parent", "child");
        if (Directory.Exists(child))
        {
            File.SetAttributes(child, FileAttributes.Directory);
        }

        Directory.Delete(_root, recursive: true);
        SqliteTestCleanup.DeleteDatabase(_dbPath);
    }

    /// <summary>すべてのフォルダとファイルの更新日時を古い時刻に固定する（親の時刻が変わらない状態にする）。</summary>
    private void PinTimes()
    {
        foreach (var path in Directory.EnumerateFileSystemEntries(_root, "*", SearchOption.AllDirectories).Append(_root))
        {
            if (Directory.Exists(path))
            {
                Directory.SetLastWriteTimeUtc(path, Old);
            }
            else
            {
                File.SetLastWriteTimeUtc(path, Old);
            }
        }
    }

    private Task SyncAsync(bool full = false) =>
        new IndexSynchronizer(new FileScanner(), batchSize: 2, racyWindow: TimeSpan.Zero)
            .SyncAsync(_db, new IndexTarget(1, _root, true, []), full);

    private async Task<List<string>> NamesAsync() =>
        await _db.Files.AsNoTracking().Select(f => f.Name).OrderBy(n => n).ToListAsync(TestContext.Current.CancellationToken);

    [Fact]
    public async Task HidingAChildFolder_RemovesItOnTheNextFastSync()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The Hidden attribute is Windows-specific.");
        await SyncAsync();
        Assert.Contains("sample.txt", await NamesAsync());

        File.SetAttributes(Path.Combine(_root, "parent", "child"), FileAttributes.Directory | FileAttributes.Hidden);
        PinTimes();
        await SyncAsync();
        var fast = await NamesAsync();

        await SyncAsync(full: true);
        Assert.Equal(await NamesAsync(), fast);
        Assert.DoesNotContain("child", fast);
        Assert.DoesNotContain("sample.txt", fast);
    }

    [Fact]
    public async Task UnhidingAChildFolder_AddsItOnTheNextFastSync()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The Hidden attribute is Windows-specific.");
        var child = Path.Combine(_root, "parent", "child");
        File.SetAttributes(child, FileAttributes.Directory | FileAttributes.Hidden);
        PinTimes();
        await SyncAsync();
        Assert.DoesNotContain("sample.txt", await NamesAsync());

        File.SetAttributes(child, FileAttributes.Directory);
        PinTimes();
        await SyncAsync();
        var fast = await NamesAsync();

        await SyncAsync(full: true);
        Assert.Equal(await NamesAsync(), fast);
        Assert.Contains("sample.txt", fast);
    }
}
