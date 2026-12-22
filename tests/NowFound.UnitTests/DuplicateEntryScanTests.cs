using Microsoft.EntityFrameworkCore;
using NowFound.Application.Indexing;
using NowFound.Infrastructure.Data;
using NowFound.Infrastructure.Indexing;

namespace NowFound.UnitTests;

/// <summary>
/// 1 回の走査で同じ名前が 2 度届いても、また DB に元の文字のまま保存できない名前があっても、
/// 一意制約（Files の DirectoryId + Name）の違反で収集が止まらないこと。
/// </summary>
public sealed class DuplicateEntryScanTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), $"nowfound-dup-{Guid.NewGuid():N}");
    private readonly string _root;
    private readonly string _dbPath;

    public DuplicateEntryScanTests()
    {
        _root = Path.Combine(_base, "root");
        _dbPath = Path.Combine(_base, "folder-1.db");
        Directory.CreateDirectory(_root);
    }

    public void Dispose() => Directory.Delete(_base, recursive: true);

    private IndexTarget Target => new(1, _root, false, []);

    private FilesDbContext OpenDb() =>
        new(new DbContextOptionsBuilder<FilesDbContext>().UseSqlite($"Data Source={_dbPath};Pooling=False").Options);

    private async Task<SyncResult> SyncAsync(FileScanner scanner)
    {
        await using var db = OpenDb();
        await db.Database.MigrateAsync(TestContext.Current.CancellationToken);
        return await new IndexSynchronizer(scanner).SyncAsync(db, Target, ct: TestContext.Current.CancellationToken);
    }

    private async Task<List<string>> StoredPathsAsync()
    {
        await using var db = OpenDb();
        var rows = await db.Rows().ToListAsync(TestContext.Current.CancellationToken);
        return [.. rows.Select(r => Path.GetRelativePath(_root, r.FullPath)).Order(StringComparer.Ordinal)];
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task Sync_EntriesEnumeratedTwice_AreStoredOnce(int parallelism)
    {
        File.WriteAllText(Path.Combine(_root, "old.txt"), "x");
        await SyncAsync(new FileScanner(maxDegreeOfParallelism: parallelism));

        // 差分更新の前に、ファイルと、中身のあるフォルダが増えた。
        File.WriteAllText(Path.Combine(_root, "new.txt"), "x");
        Directory.CreateDirectory(Path.Combine(_root, "sub"));
        File.WriteAllText(Path.Combine(_root, "sub", "inner.txt"), "x");

        var result = await SyncAsync(new DuplicatingScanner(parallelism));

        Assert.Equal(3, result.Added);
        Assert.Equal(0, result.Removed);
        Assert.Equal(["new.txt", "old.txt", "sub", Path.Combine("sub", "inner.txt")], await StoredPathsAsync());
    }

    [Fact]
    public async Task Rebuild_EntriesEnumeratedTwice_AreStoredOnce()
    {
        Directory.CreateDirectory(Path.Combine(_root, "sub"));
        File.WriteAllText(Path.Combine(_root, "sub", "inner.txt"), "x");

        var result = await new IndexRebuilder(new DuplicatingScanner(4))
            .RebuildAsync(_dbPath, Target, TestContext.Current.CancellationToken);

        Assert.Equal(2, result.Entries);
        Assert.Equal(["sub", Path.Combine("sub", "inner.txt")], await StoredPathsAsync());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task Sync_NamesWithUnpairedSurrogates_MatchTheStoredRows(int parallelism)
    {
        // Windows（NTFS）のファイル名には、対になっていないサロゲートが入り得る。
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows allows unpaired surrogates in file names.");

        File.WriteAllText(Path.Combine(_root, "a\uD800.txt"), "x");
        var directory = Path.Combine(_root, "d\uD800");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "inner.txt"), "x");
        var scanner = new FileScanner(maxDegreeOfParallelism: parallelism);
        await new IndexRebuilder(scanner).RebuildAsync(_dbPath, Target, TestContext.Current.CancellationToken);
        string[] expected = ["a\uFFFD.txt", "d\uFFFD", Path.Combine("d\uFFFD", "inner.txt")];
        Assert.Equal(expected, await StoredPathsAsync());

        var result = await SyncAsync(scanner);

        Assert.Equal((0, 0, 0), (result.Added, result.Updated, result.Removed));
        Assert.Equal(expected, await StoredPathsAsync());

        // オーナーは、置き換え後のパスではなく実際のパスから取得する。
        File.WriteAllText(Path.Combine(directory, "added.txt"), "x");
        Assert.Equal(1, (await SyncAsync(scanner)).Added);
        await using var db = OpenDb();
        Assert.All(await db.Rows().ToListAsync(TestContext.Current.CancellationToken), r => Assert.NotNull(r.Owner));
    }

    /// <summary>列挙中にフォルダが変更されたときのように、すべてのエントリを 2 度返すスキャナー。</summary>
    private sealed class DuplicatingScanner(int parallelism) : FileScanner(maxDegreeOfParallelism: parallelism)
    {
        protected override IEnumerable<FileSystemInfo> EnumerateChildren(DirectoryInfo dir) =>
            [.. base.EnumerateChildren(dir), .. base.EnumerateChildren(dir)];
    }
}
