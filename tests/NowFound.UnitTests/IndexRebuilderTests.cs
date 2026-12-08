using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NowFound.Application.Indexing;
using NowFound.Infrastructure.Data;
using NowFound.Infrastructure.Indexing;

namespace NowFound.UnitTests;

/// <summary>フル走査での files.db の作り直し（新しい DB に投入 → インデックス・FTS を作成 → オンラインバックアップで書き写し）。</summary>
public sealed class IndexRebuilderTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"nowfound-rb-{Guid.NewGuid():N}");
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"nowfound-rb-{Guid.NewGuid():N}.db");
    private FilesDbContext _db = null!;

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(_root, "one"));
        Directory.CreateDirectory(Path.Combine(_root, "two"));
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
        File.Delete(IndexRebuilder.RebuildPathFor(_dbPath));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IndexTarget One => new(1, Path.Combine(_root, "one"), true, []);

    private IndexTarget Two => new(2, Path.Combine(_root, "two"), true, []);

    private string Write(string relative, string content = "x")
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private void CreateFiles()
    {
        Write("one/report-a.txt", "a");
        Write("one/docs/report-b.pdf", "bb");
        Write("one/docs/deep/memo.docx", "ccc");
        Write("one/locked/inner/secret.txt", "dddd");
        Write("one/busy.txt", "eeeee");
        Write("two/other.txt", "ffffff");
    }

    private static IndexRebuilder Rebuilder(FileScanner? scanner = null) =>
        new(scanner ?? new OwnerScanner(), commitInterval: 3);

    private static IndexSynchronizer Synchronizer(FileScanner? scanner = null) =>
        new(scanner ?? new OwnerScanner(), batchSize: 3, racyWindow: TimeSpan.Zero);

    private async Task<HashSet<(int Folder, string Path, long? Size, bool IsDirectory, string? Owner)>> DbSnapshotAsync()
    {
        _db.ChangeTracker.Clear();
        var rows = await _db.Files.AsNoTracking()
            .Select(f => new { f.SearchFolderId, DirectoryPath = f.Directory!.Path, f.Name, f.Size, f.IsDirectory, Owner = f.Owner!.Name })
            .ToListAsync(Ct);
        return [.. rows.Select(r => (r.SearchFolderId, FilePaths.Combine(r.DirectoryPath, r.Name), r.Size, r.IsDirectory, (string?)r.Owner))];
    }

    private static HashSet<(int Folder, string Path, long? Size, bool IsDirectory, string? Owner)> DiskSnapshot(params IndexTarget[] targets) =>
        [.. targets.SelectMany(t => new FileScanner().Scan(t)
            .Select(e => (t.SearchFolderId, e.FullPath, e.Size, e.IsDirectory, (string?)("owner:" + e.Name))))];

    private async Task<List<string>> ScalarsAsync(string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={_dbPath};Pooling=False");
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var values = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            values.Add(Convert.ToString(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture)!);
        }

        return values;
    }

    private Task<List<string>> SchemaObjectsAsync() => ScalarsAsync(
        "SELECT type || ':' || name FROM sqlite_master WHERE type IN ('index', 'trigger', 'table') ORDER BY 1");

    [Fact]
    public async Task Rebuild_MatchesFileSystem_WithSameSchemaFtsStatisticsAndState()
    {
        CreateFiles();
        var schemaBefore = await SchemaObjectsAsync();

        var result = await Rebuilder().RebuildAsync(_dbPath, [One, Two], ct: Ct);

        var expected = DiskSnapshot(One, Two);
        Assert.Equal(expected.Count, result.Entries);
        Assert.Equal(0, result.PreservedEntries);
        Assert.Equal(expected, await DbSnapshotAsync());

        // スキーマ（表・インデックス・トリガー）はマイグレーションで作ったものと同じ。統計情報の表だけが増える。
        Assert.Equal(schemaBefore.Append("table:sqlite_stat1").Order(StringComparer.Ordinal), await SchemaObjectsAsync());
        Assert.NotEmpty(await ScalarsAsync("SELECT idx FROM sqlite_stat1 WHERE tbl = 'Files'"));
        Assert.Equal(["2"], await ScalarsAsync("SELECT count(*) FROM FilesFts WHERE FilesFts MATCH '\"report\"'"));
        Assert.Equal(["2"], await ScalarsAsync("SELECT count(*) FROM DirectoriesFts WHERE DirectoriesFts MATCH '\"docs\"'"));
        Assert.Equal(["wal"], await ScalarsAsync("PRAGMA journal_mode"));
        Assert.Equal(["ok"], await ScalarsAsync("PRAGMA integrity_check"));

        var states = await _db.IndexFolderStates.AsNoTracking().OrderBy(s => s.SearchFolderId).ToListAsync(Ct);
        Assert.Equal([1, 2], states.Select(s => s.SearchFolderId));
        Assert.All(states, s => Assert.Equal(s.LastScanUtc, s.LastFullScanUtc));
        Assert.False(File.Exists(IndexRebuilder.RebuildPathFor(_dbPath)));
    }

    [Fact]
    public async Task Rebuild_ReplacesPreviousContent_AndDropsFoldersNoLongerConfigured()
    {
        CreateFiles();
        await Synchronizer().SyncAllAsync(_db, [One, Two], ct: Ct);

        File.Delete(Path.Combine(_root, "one", "report-a.txt"));
        Directory.Delete(Path.Combine(_root, "one", "docs", "deep"), recursive: true);
        Write("one/added/new.txt", "new");

        await Rebuilder().RebuildAsync(_dbPath, [One], ct: Ct);

        Assert.Equal(DiskSnapshot(One), await DbSnapshotAsync());
        Assert.Equal([1], await _db.IndexFolderStates.AsNoTracking().Select(s => s.SearchFolderId).ToListAsync(Ct));
        Assert.Equal(["0"], await ScalarsAsync("SELECT count(*) FROM Directories WHERE SearchFolderId = 2"));
    }

    [Fact]
    public async Task Rebuild_WhenRootIsMissing_KeepsThatFoldersEntriesAndState()
    {
        CreateFiles();
        await Synchronizer().SyncAllAsync(_db, [One, Two], ct: Ct);
        var before = await DbSnapshotAsync();
        var stateBefore = await _db.IndexFolderStates.AsNoTracking().SingleAsync(s => s.SearchFolderId == 2, Ct);
        Directory.Delete(Path.Combine(_root, "two"), recursive: true);

        var folders = new List<(int Id, RebuildFolderResult Result)>();
        var result = await Rebuilder().RebuildAsync(_dbPath, [One, Two], (t, r) => folders.Add((t.SearchFolderId, r)), Ct);

        Assert.True(folders.Single(f => f.Id == 2).Result.RootMissing);
        Assert.Equal(before.Count(r => r.Folder == 2), result.PreservedEntries);
        Assert.Equal(before, await DbSnapshotAsync());
        var stateAfter = await _db.IndexFolderStates.AsNoTracking().SingleAsync(s => s.SearchFolderId == 2, Ct);
        Assert.Equal(stateBefore.LastScanUtc, stateAfter.LastScanUtc);
        Assert.Equal(stateBefore.SettingsHash, stateAfter.SettingsHash);
    }

    [Fact]
    public async Task Rebuild_WithReadErrors_KeepsExistingEntriesThereAndDoesNotUpdateState()
    {
        CreateFiles();
        await Synchronizer().SyncAllAsync(_db, [One], ct: Ct);
        var stateBefore = await _db.IndexFolderStates.AsNoTracking().SingleAsync(Ct);

        // 読めない箇所の外側の変更は反映され、読めない箇所（フォルダ locked の配下と、ファイル busy.txt）は以前の内容が残る。
        Write("one/added.txt", "added");
        var scanner = new FailingScanner(["locked", "busy.txt"]);
        var folders = new List<RebuildFolderResult>();
        var result = await Rebuilder(scanner).RebuildAsync(_dbPath, [One], (_, r) => folders.Add(r), Ct);

        Assert.Equal(2, Assert.Single(folders).ReadErrors);
        var rows = await DbSnapshotAsync();
        var paths = rows.Select(r => r.Path).ToHashSet();
        Assert.Contains(Path.Combine(_root, "one", "added.txt"), paths);
        Assert.Contains(Path.Combine(_root, "one", "locked"), paths);
        Assert.Contains(Path.Combine(_root, "one", "locked", "inner"), paths);
        Assert.Contains(Path.Combine(_root, "one", "locked", "inner", "secret.txt"), paths);
        Assert.Contains(Path.Combine(_root, "one", "busy.txt"), paths);
        Assert.Equal(DiskSnapshot(One), rows);
        Assert.Equal(4, result.PreservedEntries); // locked, inner, secret.txt, busy.txt
        Assert.Equal(["1"], await ScalarsAsync("SELECT count(*) FROM FilesFts WHERE FilesFts MATCH '\"secret\"'"));

        var stateAfter = await _db.IndexFolderStates.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(stateBefore.LastScanUtc, stateAfter.LastScanUtc);
    }

    [Fact]
    public async Task Rebuild_FailingBeforeCopy_LeavesFilesDbUntouchedAndRemovesWorkFile()
    {
        CreateFiles();
        await Synchronizer().SyncAllAsync(_db, [One, Two], ct: Ct);
        var before = await DbSnapshotAsync();
        Write("one/broken.txt");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Rebuilder(new ThrowingScanner("broken.txt")).RebuildAsync(_dbPath, [One, Two], ct: Ct));

        Assert.Equal(before, await DbSnapshotAsync());
        Assert.False(File.Exists(IndexRebuilder.RebuildPathFor(_dbPath)));
    }

    [Fact]
    public async Task Rebuild_WhileAReaderIsOpen_ReaderKeepsItsSnapshotThenSeesNewContent()
    {
        CreateFiles();
        await Synchronizer().SyncAllAsync(_db, [One], ct: Ct);
        Write("one/added-1.txt");
        Write("one/added-2.txt");

        // Web 役: 読み取りトランザクションを開いたまま。
        await using var reader = new SqliteConnection($"Data Source={_dbPath};Pooling=False");
        await reader.OpenAsync(Ct);
        await using (var begin = reader.CreateCommand())
        {
            begin.CommandText = "PRAGMA mmap_size=268435456; BEGIN; SELECT count(*) FROM Files;";
            await begin.ExecuteScalarAsync(Ct);
        }

        async Task<long> CountAsync()
        {
            await using var command = reader.CreateCommand();
            command.CommandText = "SELECT count(*) FROM Files;";
            return (long)(await command.ExecuteScalarAsync(Ct))!;
        }

        var before = await CountAsync();
        await Rebuilder().RebuildAsync(_dbPath, [One], ct: Ct);

        Assert.Equal(before, await CountAsync());
        await using (var commit = reader.CreateCommand())
        {
            commit.CommandText = "COMMIT;";
            await commit.ExecuteNonQueryAsync(Ct);
        }

        Assert.Equal(before + 2, await CountAsync());
    }

    [Fact]
    public async Task Rebuild_ThenIncrementalSync_KeepsFullTextSearchInSync()
    {
        CreateFiles();
        await Rebuilder().RebuildAsync(_dbPath, [One], ct: Ct);

        Write("one/docs/incremental-note.txt");
        File.Delete(Path.Combine(_root, "one", "report-a.txt"));
        var result = await Synchronizer().SyncAsync(_db, One, ct: Ct);

        Assert.Equal(1, result.Added);
        Assert.Equal(1, result.Removed);
        Assert.Equal(["1"], await ScalarsAsync("SELECT count(*) FROM FilesFts WHERE FilesFts MATCH '\"incremental\"'"));
        Assert.Equal(["1"], await ScalarsAsync("SELECT count(*) FROM FilesFts WHERE FilesFts MATCH '\"report\"'"));
        Assert.Equal(DiskSnapshot(One), await DbSnapshotAsync());
    }

    [Fact]
    public async Task Rebuild_LeftoverWorkFile_IsReplaced()
    {
        CreateFiles();
        await File.WriteAllTextAsync(IndexRebuilder.RebuildPathFor(_dbPath), "garbage from an interrupted run", Ct);

        await Rebuilder().RebuildAsync(_dbPath, [One], ct: Ct);

        Assert.Equal(DiskSnapshot(One), await DbSnapshotAsync());
    }

    [Fact]
    public async Task Rebuild_WithParallelScanner_MatchesFileSystem()
    {
        CreateFiles();
        for (var i = 0; i < 30; i++)
        {
            Write($"one/bulk{i % 5}/file{i}.txt", new string('x', i + 1));
        }

        await Rebuilder(new OwnerScanner(parallelism: 4)).RebuildAsync(_dbPath, [One, Two], ct: Ct);

        Assert.Equal(DiskSnapshot(One, Two), await DbSnapshotAsync());
    }

    private class OwnerScanner(int parallelism = 1) : FileScanner(null, parallelism)
    {
        public override string? GetOwner(string fullPath, bool isDirectory) => "owner:" + Path.GetFileName(fullPath);
    }

    private sealed class FailingScanner(string[] failingNames) : OwnerScanner
    {
        protected override ScannedEntry? CreateEntry(
            FileSystemInfo child, DirectoryInfo dir, ExcludeMatcher matcher, bool excludeHidden, ICollection<DirectoryInfo> subdirectories) =>
            failingNames.Contains(child.Name)
                ? throw new UnauthorizedAccessException("denied")
                : base.CreateEntry(child, dir, matcher, excludeHidden, subdirectories);
    }

    private sealed class ThrowingScanner(string brokenName) : OwnerScanner
    {
        protected override ScannedEntry? CreateEntry(
            FileSystemInfo child, DirectoryInfo dir, ExcludeMatcher matcher, bool excludeHidden, ICollection<DirectoryInfo> subdirectories) =>
            child.Name == brokenName
                ? throw new InvalidOperationException("broken")
                : base.CreateEntry(child, dir, matcher, excludeHidden, subdirectories);
    }
}
