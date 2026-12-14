using Microsoft.EntityFrameworkCore;
using NowFound.Application.Indexing;
using NowFound.Infrastructure.Data;
using NowFound.Infrastructure.Indexing;

namespace NowFound.UnitTests;

/// <summary>フォルダ単位の並列走査（FileScanner の maxDegreeOfParallelism &gt; 1）。</summary>
public sealed class ParallelScanTests : IAsyncLifetime
{
    private static readonly DateTime OldTime = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"nowfound-par-{Guid.NewGuid():N}");
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"nowfound-par-{Guid.NewGuid():N}.db");
    private FilesDbContext _db = null!;

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_root);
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

    private IndexTarget Target(params string[] patterns) => new(1, _root, true, patterns);

    private string Write(string relative, string content = "x")
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    /// <summary>深さ 3・各 4 フォルダ（ルートを含めて計 85 フォルダ）、各フォルダにファイル 3 件と除外対象・隠しファイルを作る。</summary>
    private void CreateTree()
    {
        void Fill(string relative, int depth)
        {
            for (var f = 0; f < 3; f++)
            {
                Write(Path.Combine(relative, $"file{f}.txt"), new string('x', f + 1));
            }

            Write(Path.Combine(relative, "skip.tmp"));
            Write(Path.Combine(relative, ".hidden"));
            if (depth == 0)
            {
                return;
            }

            for (var d = 0; d < 4; d++)
            {
                Fill(Path.Combine(relative, $"dir{depth}-{d}"), depth - 1);
            }
        }

        Fill(string.Empty, 3);
    }

    private static HashSet<(string Path, long? Size, bool IsDirectory)> Snapshot(IEnumerable<ScannedEntry> entries) =>
        [.. entries.Select(e => (e.FullPath, e.Size, e.IsDirectory))];

    private async Task<HashSet<(string Path, long? Size, bool IsDirectory)>> DbSnapshotAsync()
    {
        _db.ChangeTracker.Clear();
        var rows = await _db.Files.AsNoTracking()
            .Select(f => new { DirectoryPath = f.Directory!.Path, f.Name, f.Size, f.IsDirectory })
            .ToListAsync(TestContext.Current.CancellationToken);
        return [.. rows.Select(r => (FilePaths.Combine(r.DirectoryPath, r.Name), r.Size, r.IsDirectory))];
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(8, 8)]
    [InlineData(1000, FileScanner.MaxParallelismLimit)]
    public void MaxDegreeOfParallelism_IsClamped(int requested, int expected) =>
        Assert.Equal(expected, new FileScanner(null, requested).MaxDegreeOfParallelism);

    [Fact]
    public void Scan_Parallel_ReturnsSameEntriesAsSequential()
    {
        CreateTree();

        var sequential = Snapshot(new FileScanner().Scan(Target("*.tmp")));
        var parallel = Snapshot(new FileScanner(null, 8).Scan(Target("*.tmp")));

        // ファイル 3 件 × 85 フォルダ ＋ サブフォルダ 84 件（*.tmp と隠しファイルは除外）
        Assert.Equal(85 * 3 + 84, sequential.Count);
        Assert.Equal(sequential, parallel);
    }

    [Fact]
    public void Scan_Parallel_KeepsEntriesOfEachFolderContiguous()
    {
        CreateTree();

        var folders = new FileScanner(null, 8).Scan(Target()).Select(e => e.FolderPath).ToList();

        // 同じフォルダのエントリが連続して並び、離れて再登場しないこと。
        var runs = folders.Where((folder, i) => i == 0 || folders[i - 1] != folder).ToList();
        Assert.Equal(runs.Count, runs.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(85, runs.Count);
    }

    [Fact]
    public void Scan_Parallel_ReportsErrorsOnConsumingThreadBeforeFolderEntries()
    {
        CreateTree();
        var failing = Path.Combine(_root, "dir3-1", "dir2-2", "file1.txt");
        var consumerThread = Environment.CurrentManagedThreadId;
        var errors = new List<(string Path, int Thread)>();
        var seenFolders = new HashSet<string>(StringComparer.Ordinal);
        var folderSeenBeforeError = false;

        var entries = new FailingScanner("file1.txt", failing, 8).Scan(Target(), onError: (path, _) =>
        {
            errors.Add((path, Environment.CurrentManagedThreadId));
            folderSeenBeforeError |= seenFolders.Contains(Path.GetDirectoryName(path)!);
        }).Select(e =>
        {
            seenFolders.Add(e.FolderPath);
            return e.FullPath;
        }).ToList();

        var error = Assert.Single(errors);
        Assert.Equal(failing, error.Path);
        Assert.Equal(consumerThread, error.Thread);
        Assert.False(folderSeenBeforeError);
        Assert.DoesNotContain(failing, entries);
        Assert.Contains(Path.Combine(_root, "dir3-1", "dir2-2", "file0.txt"), entries);
    }

    [Fact]
    public void Scan_Parallel_UnexpectedErrorIsRethrownToConsumer()
    {
        CreateTree();
        var broken = Path.Combine(_root, "dir3-2", "file2.txt");

        var ex = Assert.Throws<InvalidOperationException>(
            () => new ThrowingScanner(broken, 8).Scan(Target()).ToList());
        Assert.Equal("broken", ex.Message);
    }

    [Fact]
    public void Scan_Parallel_StoppingEarlyDoesNotHang()
    {
        CreateTree();

        var first = new FileScanner(null, 4).Scan(Target()).Take(3).ToList();

        Assert.Equal(3, first.Count);
    }

    [Fact]
    public void Scan_Parallel_MissingRoot_ReturnsNothing()
    {
        var target = new IndexTarget(1, Path.Combine(_root, "missing"), true, []);

        Assert.Empty(new FileScanner(null, 4).Scan(target));
    }

    [Fact]
    public async Task Sync_Parallel_FullThenFastMode_MatchesFileSystem()
    {
        var ct = TestContext.Current.CancellationToken;
        CreateTree();
        var synchronizer = new IndexSynchronizer(new FileScanner(null, 8), batchSize: 7);

        // 初回（フル走査）
        var first = await synchronizer.SyncAsync(_db, Target("*.tmp"), ct: ct);
        var expected = Snapshot(new FileScanner().Scan(Target("*.tmp")));
        Assert.Equal(expected.Count, first.Added);
        Assert.Equal(expected, await DbSnapshotAsync());

        // フォルダの時刻を古くして、2 回目は枝刈り（読み直し省略）が並列に働くようにする。
        foreach (var dir in Directory.EnumerateDirectories(_root, "*", SearchOption.AllDirectories))
        {
            Directory.SetLastWriteTimeUtc(dir, OldTime);
        }

        Directory.SetLastWriteTimeUtc(_root, OldTime);
        await synchronizer.SyncAsync(_db, Target("*.tmp"), full: true, ct: ct);

        // 追加・削除・上書き・フォルダごと削除
        Write(Path.Combine("dir3-0", "dir2-1", "added.txt"));
        File.Delete(Path.Combine(_root, "dir3-1", "file0.txt"));
        Write(Path.Combine("dir3-2", "dir2-3", "dir1-0", "file2.txt"), "overwritten-longer");
        Directory.Delete(Path.Combine(_root, "dir3-3", "dir2-0"), recursive: true);

        var second = await synchronizer.SyncAsync(_db, Target("*.tmp"), ct: ct);

        Assert.True(second.SkippedDirectories > 0);
        Assert.Equal(1, second.Added);
        Assert.True(second.Updated >= 1);
        Assert.Equal(Snapshot(new FileScanner().Scan(Target("*.tmp"))), await DbSnapshotAsync());
    }

    [Fact]
    public void Scan_WithoutIncludeOwners_DoesNotFetchOwners()
    {
        CreateTree();
        var scanner = new OwnerCountingScanner(8);

        var entries = scanner.Scan(Target()).ToList();

        Assert.Equal(0, scanner.OwnerCalls);
        Assert.All(entries, e => Assert.False(e.OwnerResolved));
        Assert.All(entries, e => Assert.Null(e.Owner));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public void Scan_IncludeOwners_FetchesOwnerOfEveryEntryOnce(int parallelism)
    {
        CreateTree();
        var scanner = new OwnerCountingScanner(parallelism);

        var entries = scanner.Scan(Target(), includeOwners: true).ToList();

        Assert.Equal(entries.Count, scanner.OwnerCalls);
        Assert.All(entries, e =>
        {
            Assert.True(e.OwnerResolved);
            Assert.Equal("owner:" + e.Name, e.Owner);
        });
    }

    [Fact]
    public void Scan_Parallel_IncludeOwners_FetchesOwnersOnWorkerThreads()
    {
        CreateTree();
        var consumerThread = Environment.CurrentManagedThreadId;
        var scanner = new OwnerCountingScanner(8);

        _ = scanner.Scan(Target(), includeOwners: true).ToList();

        Assert.DoesNotContain(consumerThread, scanner.OwnerThreads.Keys);
    }

    [Fact]
    public async Task Sync_Parallel_FullScanUsesScannerOwners_FastModeFetchesOnlyNewEntries()
    {
        var ct = TestContext.Current.CancellationToken;
        CreateTree();
        var scanner = new OwnerCountingScanner(4);
        var synchronizer = new IndexSynchronizer(scanner, batchSize: 50);

        // 初回はフル走査: オーナーはスキャナーで 1 件につき 1 回だけ取得し、同期処理側では取り直さない。
        var first = await synchronizer.SyncAsync(_db, Target(), ct: ct);
        Assert.Equal(first.Added, scanner.OwnerCalls);
        _db.ChangeTracker.Clear();
        var owners = await _db.Files.Select(f => new { f.Name, Owner = f.Owner!.Name }).ToListAsync(ct);
        Assert.All(owners, o => Assert.Equal("owner:" + o.Name, o.Owner));

        // 高速モード: 新しいファイル（ルート直下なので親フォルダのエントリは変わらない）の分だけ取得する。
        var before = scanner.OwnerCalls;
        Write("added-later.txt");
        var second = await synchronizer.SyncAsync(_db, Target(), ct: ct);

        Assert.Equal(1, second.Added);
        Assert.Equal(before + 1, scanner.OwnerCalls);
        Assert.Equal("owner:added-later.txt", await _db.Files.Where(f => f.Name == "added-later.txt").Select(f => f.Owner!.Name).SingleAsync(ct));
    }

    // 並列走査では、ルートより先に子フォルダの結果が届くことがある。そのときルート直下を「削除→再追加」しないこと。
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sync_WhenChildFoldersArriveBeforeTheRoot_DoesNotRecreateTheRootEntries(bool full)
    {
        var ct = TestContext.Current.CancellationToken;
        CreateTree();
        await new IndexSynchronizer(new FileScanner(null, 4)).SyncAsync(_db, Target(), ct: ct);
        var idsBefore = await _db.Files.Select(f => f.Id).ToListAsync(ct);
        Write("added-later.txt");

        var result = await new IndexSynchronizer(new RootLastScanner(4)).SyncAsync(_db, Target(), full: full, ct: ct);

        Assert.Equal(1, result.Added);
        Assert.Equal(0, result.Removed);
        Assert.Equal(0, result.Updated);
        _db.ChangeTracker.Clear();
        Assert.Empty(idsBefore.Except(await _db.Files.Select(f => f.Id).ToListAsync(ct)));
    }

    [Fact]
    public async Task Sync_WhenChildFoldersArriveBeforeTheRoot_StillRemovesDeletedRootEntries()
    {
        var ct = TestContext.Current.CancellationToken;
        CreateTree();
        await new IndexSynchronizer(new FileScanner(null, 4)).SyncAsync(_db, Target(), ct: ct);
        File.Delete(Path.Combine(_root, "file0.txt"));

        var result = await new IndexSynchronizer(new RootLastScanner(4)).SyncAsync(_db, Target(), full: true, ct: ct);

        Assert.Equal(1, result.Removed);
        Assert.Equal(0, result.Added);
        Assert.False(await _db.Files.AnyAsync(f => f.Name == "file0.txt" && f.Directory!.Path == _root, ct));
    }

    /// <summary>ルート直下の結果を最後に返すスキャナー（並列走査で子フォルダの結果が先に届いた状況を再現する）。</summary>
    private sealed class RootLastScanner(int parallelism) : FileScanner(null, parallelism)
    {
        public override IEnumerable<ScannedEntry> Scan(
            IndexTarget target, IScanCache? cache = null, Action<string, Exception>? onError = null, bool includeOwners = false)
        {
            var entries = base.Scan(target, cache, onError, includeOwners).ToList();
            foreach (var entry in entries.Where(e => e.FolderPath != target.Path))
            {
                yield return entry;
            }

            foreach (var entry in entries.Where(e => e.FolderPath == target.Path))
            {
                yield return entry;
            }
        }
    }

    [Fact]
    public async Task Sync_FullScan_UnknownOwnerIsNotFetchedAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        CreateTree();
        var scanner = new OwnerCountingScanner(4) { ReturnNull = true };

        var result = await new IndexSynchronizer(scanner).SyncAsync(_db, Target(), full: true, ct: ct);

        // オーナー不明（null）も「取得済み」として扱い、同期処理側で再取得しない。
        Assert.Equal(result.Added, scanner.OwnerCalls);
        Assert.Equal(0, await _db.Files.CountAsync(f => f.OwnerId != null, ct));
    }

    private sealed class OwnerCountingScanner(int parallelism) : FileScanner(null, parallelism)
    {
        private int _ownerCalls;

        public int OwnerCalls => Volatile.Read(ref _ownerCalls);

        public System.Collections.Concurrent.ConcurrentDictionary<int, bool> OwnerThreads { get; } = new();

        public bool ReturnNull { get; init; }

        public override string? GetOwner(string fullPath, bool isDirectory)
        {
            Interlocked.Increment(ref _ownerCalls);
            OwnerThreads[Environment.CurrentManagedThreadId] = true;
            return ReturnNull ? null : "owner:" + Path.GetFileName(fullPath);
        }
    }

    private sealed class FailingScanner(string failingName, string failingPath, int parallelism) : FileScanner(null, parallelism)
    {
        protected override ScannedEntry? CreateEntry(
            FileSystemInfo child, DirectoryInfo dir, ExcludeMatcher matcher, bool excludeHidden, ICollection<DirectoryInfo> subdirectories) =>
            child.Name == failingName && child.FullName == failingPath
                ? throw new UnauthorizedAccessException("denied")
                : base.CreateEntry(child, dir, matcher, excludeHidden, subdirectories);
    }

    private sealed class ThrowingScanner(string brokenPath, int parallelism) : FileScanner(null, parallelism)
    {
        protected override ScannedEntry? CreateEntry(
            FileSystemInfo child, DirectoryInfo dir, ExcludeMatcher matcher, bool excludeHidden, ICollection<DirectoryInfo> subdirectories) =>
            child.FullName == brokenPath
                ? throw new InvalidOperationException("broken")
                : base.CreateEntry(child, dir, matcher, excludeHidden, subdirectories);
    }
}
