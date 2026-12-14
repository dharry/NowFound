using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NowFound.Application.Indexing;
using NowFound.Infrastructure.Data;
using NowFound.Infrastructure.Indexing;

namespace NowFound.UnitTests;

/// <summary>フル走査での、検索対象フォルダの DB の作り直し（新しい DB に投入 → インデックス・FTS を作成 → オンラインバックアップで書き写し）。</summary>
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

    private static FilesDbContext NewContext(string path) => new(new DbContextOptionsBuilder<FilesDbContext>()
        .UseSqlite(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString())
        .Options);

    private IndexTarget One => new(1, Path.Combine(_root, "one"), true, []);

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

    private async Task<HashSet<(string Path, long? Size, bool IsDirectory, string? Owner)>> DbSnapshotAsync()
    {
        _db.ChangeTracker.Clear();
        var rows = await _db.Files.AsNoTracking()
            .Select(f => new { DirectoryPath = f.Directory!.Path, f.Name, f.Size, f.IsDirectory, Owner = f.Owner!.Name })
            .ToListAsync(Ct);
        return [.. rows.Select(r => (FilePaths.Combine(r.DirectoryPath, r.Name), r.Size, r.IsDirectory, (string?)r.Owner))];
    }

    private static HashSet<(string Path, long? Size, bool IsDirectory, string? Owner)> DiskSnapshot(IndexTarget target) =>
        [.. new FileScanner().Scan(target).Select(e => (e.FullPath, e.Size, e.IsDirectory, (string?)("owner:" + e.Name)))];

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

        var result = await Rebuilder().RebuildAsync(_dbPath, One, Ct);

        var expected = DiskSnapshot(One);
        Assert.Equal(expected.Count, result.Entries);
        Assert.Equal(0, result.PreservedEntries);
        Assert.False(result.RootMissing);
        Assert.Equal(0, result.ReadErrors);
        Assert.Equal(expected, await DbSnapshotAsync());

        // スキーマ（表・インデックス・トリガー）はマイグレーションで作ったものと同じ。統計情報の表だけが増える。
        Assert.Equal(schemaBefore.Append("table:sqlite_stat1").Order(StringComparer.Ordinal), await SchemaObjectsAsync());
        Assert.NotEmpty(await ScalarsAsync("SELECT idx FROM sqlite_stat1 WHERE tbl = 'Files'"));
        Assert.Equal(["2"], await ScalarsAsync("SELECT count(*) FROM FilesFts WHERE FilesFts MATCH '\"report\"'"));
        Assert.Equal(["2"], await ScalarsAsync("SELECT count(*) FROM DirectoriesFts WHERE DirectoriesFts MATCH '\"docs\"'"));
        Assert.Equal(["wal"], await ScalarsAsync("PRAGMA journal_mode"));
        Assert.Equal(["ok"], await ScalarsAsync("PRAGMA integrity_check"));

        // 収集状態は、このフォルダの 1 行だけ。
        var state = await _db.IndexStates.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(1, state.SearchFolderId);
        Assert.Equal(state.LastScanUtc, state.LastFullScanUtc);
        Assert.NotEmpty(state.SettingsHash);
        Assert.False(File.Exists(IndexRebuilder.RebuildPathFor(_dbPath)));
    }

    [Fact]
    public async Task Rebuild_ReplacesPreviousContent()
    {
        CreateFiles();
        await Synchronizer().SyncAsync(_db, One, ct: Ct);

        File.Delete(Path.Combine(_root, "one", "report-a.txt"));
        Directory.Delete(Path.Combine(_root, "one", "docs", "deep"), recursive: true);
        Write("one/added/new.txt", "new");

        await Rebuilder().RebuildAsync(_dbPath, One, Ct);

        Assert.Equal(DiskSnapshot(One), await DbSnapshotAsync());
        Assert.Equal([1], await _db.IndexStates.AsNoTracking().Select(s => s.SearchFolderId).ToListAsync(Ct));
    }

    [Fact]
    public async Task Rebuild_WhenRootIsMissing_KeepsTheEntriesAndState()
    {
        CreateFiles();
        await Synchronizer().SyncAsync(_db, One, ct: Ct);
        var before = await DbSnapshotAsync();
        var stateBefore = await _db.IndexStates.AsNoTracking().SingleAsync(Ct);
        Directory.Delete(Path.Combine(_root, "one"), recursive: true);

        var result = await Rebuilder().RebuildAsync(_dbPath, One, Ct);

        Assert.True(result.RootMissing);
        Assert.Equal(0, result.Entries);
        Assert.Equal(before.Count, result.PreservedEntries);
        Assert.Equal(before, await DbSnapshotAsync());
        var stateAfter = await _db.IndexStates.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(stateBefore.LastScanUtc, stateAfter.LastScanUtc);
        Assert.Equal(stateBefore.SettingsHash, stateAfter.SettingsHash);
        Assert.Equal(["ok"], await ScalarsAsync("PRAGMA integrity_check"));
    }

    [Fact]
    public async Task Rebuild_WhenRootIsMissingAndThereIsNoDatabaseYet_CreatesAnEmptyDatabaseWithoutState()
    {
        var path = Path.Combine(_root, "new-db", "folder-9.db");

        var result = await Rebuilder().RebuildAsync(path, new IndexTarget(9, Path.Combine(_root, "nowhere"), true, []), Ct);

        Assert.True(result.RootMissing);
        Assert.Equal(0, result.PreservedEntries);
        await using var db = NewContext(path);
        Assert.Equal(0, await db.Files.CountAsync(Ct));
        Assert.Equal(0, await db.IndexStates.CountAsync(Ct)); // 収集状態がないので、次の実行はフル走査になる。
    }

    [Fact]
    public async Task Rebuild_WhenThereIsNoDatabaseYet_CreatesTheDirectoryAndTheDatabaseWithTheFullSchema()
    {
        CreateFiles();
        var path = Path.Combine(_root, "new-db", "nested", "folder-1.db");
        Assert.False(File.Exists(path));

        var result = await Rebuilder().RebuildAsync(path, One, Ct);

        Assert.True(File.Exists(path));
        Assert.False(File.Exists(IndexRebuilder.RebuildPathFor(path)));
        Assert.Equal(DiskSnapshot(One).Count, result.Entries);
        await using var db = NewContext(path);
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(Ct));
        Assert.Equal(DiskSnapshot(One).Count, await db.Files.CountAsync(Ct));
        Assert.Equal(1, (await db.IndexStates.AsNoTracking().SingleAsync(Ct)).SearchFolderId);

        // 検索用のインデックス・FTS・統計情報が揃っている。
        await using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT (SELECT count(*) FROM FilesFts WHERE FilesFts MATCH '\"report\"'), " +
            "(SELECT count(*) FROM sqlite_master WHERE type = 'index' AND name = 'IX_Files_CreatedAt'), " +
            "(SELECT count(*) FROM sqlite_stat1 WHERE tbl = 'Files')";
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        Assert.Equal(2, reader.GetInt64(0));
        Assert.Equal(1, reader.GetInt64(1));
        Assert.True(reader.GetInt64(2) > 0);
    }

    [Fact]
    public async Task Rebuild_WithReadErrors_KeepsExistingEntriesThereAndDoesNotUpdateState()
    {
        CreateFiles();
        await Synchronizer().SyncAsync(_db, One, ct: Ct);
        var stateBefore = await _db.IndexStates.AsNoTracking().SingleAsync(Ct);

        // 読めない箇所の外側の変更は反映され、読めない箇所（フォルダ locked の配下と、ファイル busy.txt）は以前の内容が残る。
        Write("one/added.txt", "added");
        var scanner = new FailingScanner(["locked", "busy.txt"]);
        var result = await Rebuilder(scanner).RebuildAsync(_dbPath, One, Ct);

        Assert.Equal(2, result.ReadErrors);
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

        var stateAfter = await _db.IndexStates.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(stateBefore.LastScanUtc, stateAfter.LastScanUtc);
    }

    [Fact]
    public async Task Rebuild_FailingBeforeCopy_LeavesFilesDbUntouchedAndRemovesWorkFile()
    {
        CreateFiles();
        await Synchronizer().SyncAsync(_db, One, ct: Ct);
        var before = await DbSnapshotAsync();
        Write("one/broken.txt");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Rebuilder(new ThrowingScanner("broken.txt")).RebuildAsync(_dbPath, One, Ct));

        Assert.Equal(before, await DbSnapshotAsync());
        Assert.False(File.Exists(IndexRebuilder.RebuildPathFor(_dbPath)));
    }

    [Fact]
    public async Task Rebuild_WhileAReaderIsOpen_ReaderKeepsItsSnapshotThenSeesNewContent()
    {
        CreateFiles();
        await Synchronizer().SyncAsync(_db, One, ct: Ct);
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
        await Rebuilder().RebuildAsync(_dbPath, One, Ct);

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
        await Rebuilder().RebuildAsync(_dbPath, One, Ct);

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

        await Rebuilder().RebuildAsync(_dbPath, One, Ct);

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

        await Rebuilder(new OwnerScanner(parallelism: 4)).RebuildAsync(_dbPath, One, Ct);

        Assert.Equal(DiskSnapshot(One), await DbSnapshotAsync());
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
