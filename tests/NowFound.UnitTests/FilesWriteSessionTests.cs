using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NowFound.Application.Indexing;
using NowFound.Infrastructure.Data;
using NowFound.Infrastructure.Indexing;

namespace NowFound.UnitTests;

public sealed class FilesWriteSessionTests : IAsyncLifetime
{
    private static readonly DateTime Modified = new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc).AddTicks(1234567);
    private static readonly DateTime Created = new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(7654321);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"nowfound-ws-{Guid.NewGuid():N}");
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"nowfound-ws-{Guid.NewGuid():N}.db");
    private FilesDbContext _db = null!;

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _db = NewContext();
        await _db.Database.MigrateAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _db.DisposeAsync();
        Directory.Delete(_root, recursive: true);
        SqliteTestCleanup.DeleteDatabase(_dbPath);
    }

    private FilesDbContext NewContext() => new(new DbContextOptionsBuilder<FilesDbContext>()
        .UseSqlite($"Data Source={_dbPath}")
        .AddInterceptors(new SqlitePragmaInterceptor())
        .Options);

    private static ScannedEntry Entry(string name, long? size = 10, bool isDirectory = false) =>
        new(name, @"C:\data", $@"C:\data\{name}", isDirectory, size, isDirectory ? string.Empty : "txt", Owner: null, Modified, Created);

    /// <summary>セッションとは別の接続で、コミット済みの件数を数える。</summary>
    private async Task<long> CommittedFileCountAsync()
    {
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Files;";
        return (long)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
    }

    [Fact]
    public async Task Writes_AreCommittedEveryInterval()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var session = await FilesWriteSession.BeginAsync(_db, commitInterval: 3, ct);

        var dirId = await session.InsertDirectoryAsync(1, @"C:\data", ct);  // 1 件目
        await session.InsertFileAsync(1, dirId, Entry("a.txt"), null, ct); // 2
        await session.InsertFileAsync(1, dirId, Entry("b.txt"), null, ct); // 3 → コミット
        Assert.Equal(1, session.CommitCount);
        Assert.Equal(2, await CommittedFileCountAsync());

        await session.InsertFileAsync(1, dirId, Entry("c.txt"), null, ct); // 1（未コミット）
        Assert.Equal(2, await CommittedFileCountAsync());

        await session.CompleteAsync(ct);
        Assert.Equal(2, session.CommitCount);
        Assert.Equal(3, await CommittedFileCountAsync());
    }

    [Fact]
    public async Task Dispose_WithoutComplete_RollsBackOnlyUncommittedWrites()
    {
        var ct = TestContext.Current.CancellationToken;
        await using (var session = await FilesWriteSession.BeginAsync(_db, commitInterval: 2, ct))
        {
            var dirId = await session.InsertDirectoryAsync(1, @"C:\data", ct);
            await session.InsertFileAsync(1, dirId, Entry("kept.txt"), null, ct); // ここでコミット
            await session.InsertFileAsync(1, dirId, Entry("lost.txt"), null, ct);
        }

        _db.ChangeTracker.Clear();
        Assert.Equal(["kept.txt"], await _db.Files.Select(f => f.Name).ToListAsync(ct));

        // 破棄後も同じコンテキストで続けて使える（トランザクション・接続が残っていない）。
        Assert.Null(_db.Database.CurrentTransaction);
        Assert.Equal(1, await _db.Directories.CountAsync(ct));
    }

    [Fact]
    public async Task InsertedRows_RoundTripThroughEfCoreAndLoad()
    {
        var ct = TestContext.Current.CancellationToken;
        int dirId, ownerId;
        await using (var session = await FilesWriteSession.BeginAsync(_db, commitInterval: 100, ct))
        {
            dirId = await session.InsertDirectoryAsync(7, @"C:\data", ct);
            ownerId = await session.InsertOwnerAsync(@"DOMAIN\alice", ct);
            await session.InsertFileAsync(7, dirId, Entry("report.txt", size: 1234), ownerId, ct);
            await session.InsertFileAsync(7, dirId, Entry("sub", size: null, isDirectory: true), null, ct);

            var loaded = (await session.LoadFolderFilesAsync(dirId, ct)).OrderBy(f => f.Name).ToList();
            Assert.Equal(2, loaded.Count);
            Assert.Equal(new StoredFile(loaded[0].Id, "report.txt", false, 1234, ownerId, Modified, Created), loaded[0]);
            Assert.True(loaded[1].IsDirectory);
            Assert.Null(loaded[1].Size);
            Assert.Null(loaded[1].OwnerId);

            await session.CompleteAsync(ct);
        }

        // EF Core から読んでも同じ値（日時の書式が EF Core と同じであること）。
        _db.ChangeTracker.Clear();
        var file = await _db.Files.Include(f => f.Directory).Include(f => f.Owner).SingleAsync(f => f.Name == "report.txt", ct);
        Assert.Equal(7, file.SearchFolderId);
        Assert.Equal(@"C:\data", file.Directory!.Path);
        Assert.Equal(@"DOMAIN\alice", file.Owner!.Name);
        Assert.Equal("txt", file.Extension);
        Assert.Equal(Modified.Ticks, file.ModifiedAt.Ticks);
        Assert.Equal(Created.Ticks, file.CreatedAt.Ticks);
    }

    [Fact]
    public async Task UpdateAndDelete_AreApplied_AndFullTextIndexFollows()
    {
        var ct = TestContext.Current.CancellationToken;
        await using (var session = await FilesWriteSession.BeginAsync(_db, commitInterval: 100, ct))
        {
            var dirId = await session.InsertDirectoryAsync(1, @"C:\data", ct);
            await session.InsertFileAsync(1, dirId, Entry("alpha-report.txt"), null, ct);
            await session.InsertFileAsync(1, dirId, Entry("beta-report.txt"), null, ct);
            var rows = await session.LoadFolderFilesAsync(dirId, ct);

            var alpha = rows.Single(r => r.Name == "alpha-report.txt");
            var beta = rows.Single(r => r.Name == "beta-report.txt");
            await session.UpdateFileAsync(alpha.Id, Entry("alpha-report.txt", size: 999) with { Extension = "log" }, null, ct);
            await session.DeleteFileAsync(beta.Id, ct);
            await session.CompleteAsync(ct);
        }

        _db.ChangeTracker.Clear();
        var remaining = await _db.Files.SingleAsync(ct);
        Assert.Equal("alpha-report.txt", remaining.Name);
        Assert.Equal(999, remaining.Size);
        Assert.Equal("log", remaining.Extension);

        var ftsHits = await _db.Database.SqlQuery<long>($"SELECT rowid AS Value FROM FilesFts WHERE FilesFts MATCH {"\"report\""}")
            .ToListAsync(ct);
        Assert.Equal([remaining.Id], ftsHits);
    }

    [Fact]
    public async Task Complete_Twice_Throws()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var session = await FilesWriteSession.BeginAsync(_db, commitInterval: 10, ct);
        await session.CompleteAsync(ct);

        await Assert.ThrowsAsync<InvalidOperationException>(() => session.CompleteAsync(ct));
    }

    [Fact]
    public async Task Sync_FailingMidway_RollsBackAndNextRunRecovers()
    {
        var ct = TestContext.Current.CancellationToken;
        for (var d = 0; d < 5; d++)
        {
            for (var f = 0; f < 4; f++)
            {
                var path = Path.Combine(_root, $"dir{d}", $"file{f}.txt");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, new string('x', f + 1), ct);
            }
        }

        var target = new IndexTarget(1, _root, true, []);
        var brokenPath = Path.Combine(_root, "dir3", "file2.txt");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => new IndexSynchronizer(new BrokenScanner(brokenPath), batchSize: 4).SyncAsync(_db, target, ct: ct));

        // 失敗したので状態は保存されない。次の実行は（途中までコミットされた内容があっても）正しく揃う。
        Assert.Equal(0, await _db.IndexFolderStates.CountAsync(ct));
        await new IndexSynchronizer(new FileScanner(), batchSize: 4).SyncAsync(_db, target, ct: ct);

        _db.ChangeTracker.Clear();
        var rows = await _db.Files.Select(f => new { f.Directory!.Path, f.Name, f.Size }).ToListAsync(ct);
        var actual = rows.Select(r => (FilePaths.Combine(r.Path, r.Name), r.Size)).ToHashSet();
        var expected = new FileScanner().Scan(target).Select(e => (e.FullPath, e.Size)).ToHashSet();
        Assert.Equal(expected, actual);
        Assert.Equal(expected.Count, rows.Count);
    }

    private sealed class BrokenScanner(string brokenPath) : FileScanner
    {
        protected override ScannedEntry? CreateEntry(
            FileSystemInfo child, DirectoryInfo dir, ExcludeMatcher matcher, bool excludeHidden, ICollection<DirectoryInfo> subdirectories) =>
            child.FullName == brokenPath
                ? throw new InvalidOperationException("broken")
                : base.CreateEntry(child, dir, matcher, excludeHidden, subdirectories);
    }
}
