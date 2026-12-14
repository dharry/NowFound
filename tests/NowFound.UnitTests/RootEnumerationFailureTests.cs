using Microsoft.EntityFrameworkCore;
using NowFound.Application.Indexing;
using NowFound.Infrastructure.Data;
using NowFound.Infrastructure.Indexing;

namespace NowFound.UnitTests;

/// <summary>ルートを列挙できなかった走査では、直下の既存行を削除せず、収集状態も更新しない。</summary>
public sealed class RootEnumerationFailureTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"nowfound-rootfail-{Guid.NewGuid():N}");
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"nowfound-rootfaildb-{Guid.NewGuid():N}.db");
    private FilesDbContext _db = null!;

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(_root, "sub"));
        File.WriteAllText(Path.Combine(_root, "a.txt"), "x");
        File.WriteAllText(Path.Combine(_root, "sub", "b.txt"), "x");
        _db = new FilesDbContext(new DbContextOptionsBuilder<FilesDbContext>()
            .UseSqlite($"Data Source={_dbPath}")
            .AddInterceptors(new SqlitePragmaInterceptor())
            .Options);
        await _db.Database.MigrateAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _db.DisposeAsync();
        Directory.Delete(_root, recursive: true);
        SqliteTestCleanup.DeleteDatabase(_dbPath);
    }

    private IndexTarget Target => new(1, _root, true, []);

    private async Task<List<string>> NamesAsync() =>
        await _db.Files.AsNoTracking().Select(f => f.Name).OrderBy(n => n).ToListAsync(TestContext.Current.CancellationToken);

    /// <summary>ルートの読み取りに失敗し、1 件も返さない走査。</summary>
    private sealed class RootFailingScanner : FileScanner
    {
        public override IEnumerable<ScannedEntry> Scan(
            IndexTarget target, IScanCache? cache = null, Action<string, Exception>? onError = null, bool includeOwners = false)
        {
            onError?.Invoke(new DirectoryInfo(target.Path).FullName, new UnauthorizedAccessException("denied"));
            yield break;
        }
    }

    [Fact]
    public async Task WhenTheRootCannotBeRead_ExistingRowsAndTheScanTimeAreKept()
    {
        await new IndexSynchronizer(new FileScanner()).SyncAsync(_db, Target, ct: TestContext.Current.CancellationToken);
        var before = await NamesAsync();
        var lastScan = (await _db.IndexStates.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken)).LastScanUtc;

        var result = await new IndexSynchronizer(new RootFailingScanner()).SyncAsync(_db, Target, ct: TestContext.Current.CancellationToken);

        Assert.Equal(0, result.Removed);
        Assert.Equal(before, await NamesAsync());
        Assert.Contains("b.txt", before);
        Assert.Equal(lastScan, (await _db.IndexStates.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken)).LastScanUtc);
    }

    [Fact]
    public async Task WhenTheRootIsReallyEmptied_TheRowsAreRemoved()
    {
        await new IndexSynchronizer(new FileScanner()).SyncAsync(_db, Target, ct: TestContext.Current.CancellationToken);
        File.Delete(Path.Combine(_root, "a.txt"));
        Directory.Delete(Path.Combine(_root, "sub"), recursive: true);

        await new IndexSynchronizer(new FileScanner()).SyncAsync(_db, Target, ct: TestContext.Current.CancellationToken);

        Assert.Empty(await NamesAsync());
    }
}
