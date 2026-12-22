using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using NowFound.Application.Indexing;
using NowFound.Domain.Entities;
using NowFound.Indexer;
using NowFound.Infrastructure.Data;
using NowFound.Infrastructure.Indexing;

namespace NowFound.UnitTests;

/// <summary>検索対象フォルダごとに DB（folder-{Id}.db）を収集する Indexer の流れ（DB の作成・差分更新・ロック・削除されたフォルダの後片付け）。</summary>
public sealed class IndexRunnerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"nowfound-runner-{Guid.NewGuid():N}");
    private readonly string _filesDir;
    private readonly FilesDbFactory _factory;

    public IndexRunnerTests()
    {
        _filesDir = Path.Combine(_root, "files");
        _factory = new FilesDbFactory(_filesDir);
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        SqliteTestCleanup.DeleteDirectory(_filesDir);
        Directory.Delete(_root, recursive: true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IndexTarget Folder(int id, params string[] excludePatterns) => new(id, Path.Combine(_root, $"share{id}"), true, excludePatterns);

    private void Write(int folder, string relative, string content = "x")
    {
        var path = Path.Combine(_root, $"share{folder}", relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private IndexRunner Runner() => new(_factory, new FileScanner());

    private async Task<List<string>> NamesAsync(int folderId)
    {
        using var db = _factory.OpenForRead(folderId);
        Assert.NotNull(db);
        return await db.Files.AsNoTracking().Where(f => !f.IsDirectory).Select(f => f.Name).OrderBy(n => n).ToListAsync(Ct);
    }

    [Fact]
    public async Task FirstRun_CreatesOneDatabasePerFolder_WithOnlyThatFoldersEntries()
    {
        Write(1, "a.txt");
        Write(1, "docs/b.txt");
        Write(2, "c.txt");
        var completed = new List<FolderRunResult>();

        var result = await Runner().RunAsync([Folder(1), Folder(2)], [], full: false, completed.Add, Ct);

        Assert.Equal([1, 2], _factory.ExistingFolderIds());
        Assert.Equal(["a.txt", "b.txt"], await NamesAsync(1));
        Assert.Equal(["c.txt"], await NamesAsync(2));

        // DB がまだないフォルダは、差分更新ではなく作り直し（インデックスを外して一括投入）で作る。
        Assert.All(result.Folders, f => Assert.Equal(FolderRunStatus.Rebuilt, f.Status));
        Assert.All(result.Folders, f => Assert.True(f.FullScan));
        Assert.Equal([1, 2], completed.Select(f => f.Target.SearchFolderId));
        Assert.False(result.AnySkipped);
        Assert.Empty(result.RemovedDatabases);

        // 収集状態は、各 DB に自分のフォルダの 1 行だけ。
        foreach (var id in new[] { 1, 2 })
        {
            using var db = _factory.OpenForRead(id)!;
            Assert.Equal([id], await db.IndexStates.Select(s => s.SearchFolderId).ToListAsync(Ct));
        }
    }

    [Fact]
    public async Task CollectedDatabase_HasStatisticsAndWal_ForTheWeb()
    {
        Write(1, "a.txt");

        await Runner().RunAsync([Folder(1)], [], full: false, ct: Ct);

        using var db = _factory.OpenForRead(1)!;
        var stats = await db.Database.SqlQueryRaw<string>("SELECT tbl AS Value FROM sqlite_stat1").ToListAsync(Ct);
        Assert.Contains("Files", stats); // 件数の表示（情報画面）が読む統計情報
        Assert.Equal(["wal"], await db.Database.SqlQueryRaw<string>("SELECT journal_mode AS Value FROM pragma_journal_mode").ToListAsync(Ct));
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(Ct));
    }

    [Fact]
    public async Task SecondRun_AppliesChangesIncrementally_PerFolder()
    {
        Write(1, "keep.txt");
        Write(1, "gone.txt");
        Write(2, "other.txt");
        await Runner().RunAsync([Folder(1), Folder(2)], [], full: false, ct: Ct);

        File.Delete(Path.Combine(_root, "share1", "gone.txt"));
        Write(1, "new.txt");

        var result = await Runner().RunAsync([Folder(1), Folder(2)], [], full: false, ct: Ct);

        Assert.All(result.Folders, f => Assert.Equal(FolderRunStatus.Synced, f.Status));
        var first = result.Folders.Single(f => f.Target.SearchFolderId == 1);
        Assert.Equal(1, first.Sync!.Added);
        Assert.Equal(1, first.Sync.Removed);
        Assert.False(first.FullScan);
        Assert.Equal(["keep.txt", "new.txt"], await NamesAsync(1));
        Assert.Equal(["other.txt"], await NamesAsync(2));
    }

    [Fact]
    public async Task Full_RebuildsEveryFolderDatabase()
    {
        Write(1, "a.txt");
        Write(2, "b.txt");
        await Runner().RunAsync([Folder(1), Folder(2)], [], full: false, ct: Ct);
        Write(1, "added.txt");

        var result = await Runner().RunAsync([Folder(1), Folder(2)], [], full: true, ct: Ct);

        Assert.All(result.Folders, f => Assert.Equal(FolderRunStatus.Rebuilt, f.Status));
        Assert.Equal(["a.txt", "added.txt"], await NamesAsync(1));
        Assert.Empty(Directory.GetFiles(_filesDir, "*.rebuild"));
    }

    [Fact]
    public async Task OnlyFolders_ProcessesTheSelectedFoldersOnly_AndKeepsTheOthersDatabases()
    {
        Write(1, "a.txt");
        Write(2, "b.txt");
        Write(3, "c.txt");
        await Runner().RunAsync([Folder(1), Folder(2), Folder(3)], [], full: false, ct: Ct);
        Write(2, "b2.txt");
        Write(3, "c2.txt");

        var result = await Runner().RunAsync([Folder(1), Folder(2), Folder(3)], [2], full: false, ct: Ct);

        Assert.Equal([2], result.Folders.Select(f => f.Target.SearchFolderId));
        Assert.Equal(["b.txt", "b2.txt"], await NamesAsync(2));
        Assert.Equal(["c.txt"], await NamesAsync(3)); // 指定しなかったフォルダは、そのまま（変更を反映しない）。
        Assert.Empty(result.RemovedDatabases);        // 指定しなかったフォルダの DB は、削除されたものとは扱わない。
        Assert.Equal([1, 2, 3], _factory.ExistingFolderIds());
    }

    [Fact]
    public async Task OnlyFolders_FirstRun_CreatesOnlyTheSelectedDatabase()
    {
        Write(1, "a.txt");
        Write(2, "b.txt");

        await Runner().RunAsync([Folder(1), Folder(2)], [2], full: false, ct: Ct);

        Assert.Equal([2], _factory.ExistingFolderIds());
    }

    [Fact]
    public void FindUnknownFolders_ReturnsTheIdsNotInMainDb()
    {
        Assert.Equal([9], IndexRunner.FindUnknownFolders([Folder(1), Folder(2)], [1, 9]));
        Assert.Empty(IndexRunner.FindUnknownFolders([Folder(1)], []));
    }

    [Fact]
    public async Task FolderLockedByAnotherIndexer_IsSkipped_AndTheOtherFoldersAreStillProcessed()
    {
        Write(1, "a.txt");
        Write(2, "b.txt");
        Directory.CreateDirectory(_filesDir);
        using var held = IndexerLock.TryAcquire(_factory.PathFor(1));
        Assert.NotNull(held);

        var result = await Runner().RunAsync([Folder(1), Folder(2)], [], full: false, ct: Ct);

        Assert.Equal(FolderRunStatus.SkippedLocked, result.Folders.Single(f => f.Target.SearchFolderId == 1).Status);
        Assert.Equal(FolderRunStatus.Rebuilt, result.Folders.Single(f => f.Target.SearchFolderId == 2).Status);
        Assert.True(result.AnySkipped);
        Assert.False(_factory.Exists(1));
        Assert.Equal(["b.txt"], await NamesAsync(2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedFolder_IsReported_AndTheOtherFoldersAreStillProcessed(bool full)
    {
        Write(1, "a.txt");
        Write(2, "b.txt");
        Write(3, "c.txt");
        IndexTarget[] targets = [Folder(1), Folder(2), Folder(3)];
        await Runner().RunAsync(targets, [], full: false, ct: Ct);
        Write(1, "a2.txt");
        Write(2, "b2.txt");
        Write(3, "c2.txt");
        var completed = new List<FolderRunResult>();

        var result = await new IndexRunner(_factory, new FailingScanner(2)).RunAsync(targets, [], full, completed.Add, Ct);

        var succeeded = full ? FolderRunStatus.Rebuilt : FolderRunStatus.Synced;
        Assert.Equal([succeeded, FolderRunStatus.Failed, succeeded], result.Folders.Select(f => f.Status));
        Assert.Equal(result.Folders, completed);
        Assert.True(result.AnyFailed);
        Assert.Equal("scan failed", result.Folders[1].Error!.Message);
        Assert.Equal(["a.txt", "a2.txt"], await NamesAsync(1));
        Assert.Equal(["b.txt"], await NamesAsync(2)); // 失敗したフォルダは、以前の内容のまま検索できる。
        Assert.Equal(["c.txt", "c2.txt"], await NamesAsync(3));

        // ロックを残さないので、原因がなくなれば次の実行で収集できる。
        var retry = await Runner().RunAsync(targets, [], full: false, ct: Ct);
        Assert.False(retry.AnyFailed);
        Assert.Equal(["b.txt", "b2.txt"], await NamesAsync(2));
    }

    [Fact]
    public async Task CancelledDuringAFolder_StopsWithoutProcessingTheRest()
    {
        Write(1, "a.txt");
        Write(2, "b.txt");
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new IndexRunner(_factory, new CancellingScanner(cts))
            .RunAsync([Folder(1), Folder(2)], [], full: false, ct: cts.Token));

        Assert.Empty(_factory.ExistingFolderIds());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealProcess_WithAFailedFolder_CollectsTheOthersAndExitsWithCode3(bool alsoLocked)
    {
        var dll = typeof(IndexerOptions).Assembly.Location;
        Assert.SkipUnless(
            File.Exists(Path.ChangeExtension(dll, ".runtimeconfig.json")),
            "The indexer's runtime configuration is not in the test output.");

        var mainDb = Path.Combine(_root, "main.db");
        await using (var main = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={mainDb};Pooling=False").Options))
        {
            await main.Database.MigrateAsync(Ct);
            foreach (var id in new[] { 1, 2, 3 })
            {
                Write(id, $"file{id}.txt");
                main.SearchFolders.Add(new SearchFolder { Id = id, Name = $"F{id}", Path = Folder(id).Path });
            }

            await main.SaveChangesAsync(Ct);
        }

        // フォルダ 1 の DB が壊れている。
        Directory.CreateDirectory(_filesDir);
        await File.WriteAllTextAsync(_factory.PathFor(1), new string('x', 8192), Ct);
        using var held = alsoLocked ? IndexerLock.TryAcquire(_factory.PathFor(3)) : null;

        using var process = Process.Start(new ProcessStartInfo("dotnet", $"\"{dll}\" --main-db \"{mainDb}\" --files-dir \"{_filesDir}\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = _root,
        })!;
        var stderrTask = process.StandardError.ReadToEndAsync(Ct);
        var stdout = await process.StandardOutput.ReadToEndAsync(Ct);
        var stderr = await stderrTask;
        Assert.True(process.WaitForExit(30_000), "プロセスが終了しない");

        Assert.Equal(3, process.ExitCode);
        Assert.Contains("[failed]", stdout);
        Assert.Contains("Failed search folder(s) 1 ", stderr);
        Assert.Equal(["file2.txt"], await NamesAsync(2));
        Assert.Equal(alsoLocked, stderr.Contains("Skipped search folder(s) 3"));
        Assert.Equal(!alsoLocked, _factory.Exists(3));
    }

    private sealed class FailingScanner(int failingFolderId) : FileScanner
    {
        public override IEnumerable<ScannedEntry> Scan(
            IndexTarget target, IScanCache? cache = null, Action<string, Exception>? onError = null, bool includeOwners = false) =>
            target.SearchFolderId == failingFolderId
                ? throw new InvalidOperationException("scan failed")
                : base.Scan(target, cache, onError, includeOwners);
    }

    private sealed class CancellingScanner(CancellationTokenSource cts) : FileScanner
    {
        public override IEnumerable<ScannedEntry> Scan(
            IndexTarget target, IScanCache? cache = null, Action<string, Exception>? onError = null, bool includeOwners = false)
        {
            cts.Cancel();
            return base.Scan(target, cache, onError, includeOwners);
        }
    }

    [Fact]
    public async Task LockIsReleased_WhenTheRunEnds()
    {
        Write(1, "a.txt");

        await Runner().RunAsync([Folder(1)], [], full: false, ct: Ct);

        using var again = IndexerLock.TryAcquire(_factory.PathFor(1));
        Assert.NotNull(again);
    }

    [Fact]
    public async Task DatabaseOfADeletedFolder_IsRemoved_WithItsSidecarFiles()
    {
        Write(1, "a.txt");
        Write(2, "b.txt");
        await Runner().RunAsync([Folder(1), Folder(2)], [], full: false, ct: Ct);
        Assert.Equal([1, 2], _factory.ExistingFolderIds());

        // フォルダ 2 は Web で削除された（main.db にない）。
        var result = await Runner().RunAsync([Folder(1)], [], full: false, ct: Ct);

        Assert.Equal([2], result.RemovedDatabases);
        Assert.Equal([1], _factory.ExistingFolderIds());
        Assert.Empty(Directory.GetFiles(_filesDir, "folder-2.db*"));
        Assert.Equal(["a.txt"], await NamesAsync(1));
    }

    [Fact]
    public async Task DatabaseOfADeletedFolder_IsRemovedEvenWhenOnlyOtherFoldersAreSelected()
    {
        Write(1, "a.txt");
        Write(2, "b.txt");
        await Runner().RunAsync([Folder(1), Folder(2)], [], full: false, ct: Ct);

        var result = await Runner().RunAsync([Folder(1)], [1], full: false, ct: Ct);

        Assert.Equal([2], result.RemovedDatabases);
    }

    [Fact]
    public async Task DatabaseOfAFolderAddedAfterTheListWasLoaded_IsKept()
    {
        Write(1, "a.txt");
        Write(2, "b.txt");
        await Runner().RunAsync([Folder(1), Folder(2)], [], full: false, ct: Ct);

        // 開始時の一覧にはフォルダ 2 がないが、最新の main.db にはある（実行中に追加され、別の Indexer が収集済み）。
        var result = await Runner().RunAsync(
            [Folder(1)], [1], full: false, ct: Ct, loadCurrentFolderIds: _ => Task.FromResult<IReadOnlyCollection<int>>([1, 2]));

        Assert.Empty(result.RemovedDatabases);
        Assert.True(_factory.Exists(2));
    }

    [Fact]
    public async Task DatabaseOfADeletedFolder_IsKept_WhenTheLatestDefinitionCannotBeRead()
    {
        Write(1, "a.txt");
        Write(2, "b.txt");
        await Runner().RunAsync([Folder(1), Folder(2)], [], full: false, ct: Ct);

        var result = await Runner().RunAsync(
            [Folder(1)], [1], full: false, ct: Ct, loadCurrentFolderIds: _ => throw new IOException("main.db is locked"));

        Assert.Empty(result.RemovedDatabases);
        Assert.True(_factory.Exists(2));
    }

    [Fact]
    public async Task DatabaseOfAReallyDeletedFolder_IsRemoved_WhenTheLatestDefinitionConfirmsIt()
    {
        Write(1, "a.txt");
        Write(2, "b.txt");
        await Runner().RunAsync([Folder(1), Folder(2)], [], full: false, ct: Ct);

        var result = await Runner().RunAsync(
            [Folder(1)], [1], full: false, ct: Ct, loadCurrentFolderIds: _ => Task.FromResult<IReadOnlyCollection<int>>([1]));

        Assert.Equal([2], result.RemovedDatabases);
        Assert.False(_factory.Exists(2));
    }

    [Fact]
    public async Task DatabaseOfADeletedFolder_ThatAnotherIndexerIsProcessing_IsKept()
    {
        Write(1, "a.txt");
        Write(2, "b.txt");
        await Runner().RunAsync([Folder(1), Folder(2)], [], full: false, ct: Ct);
        using var held = IndexerLock.TryAcquire(_factory.PathFor(2));
        Assert.NotNull(held);

        var result = await Runner().RunAsync([Folder(1)], [], full: false, ct: Ct);

        Assert.Empty(result.RemovedDatabases);
        Assert.True(_factory.Exists(2));
    }

    [Fact]
    public async Task ChangedSettings_ForceAFullScanEvenInFastMode()
    {
        Write(1, "a.txt");
        Write(1, "skip.tmp");
        await Runner().RunAsync([Folder(1)], [], full: false, ct: Ct);
        Assert.Equal(["a.txt", "skip.tmp"], await NamesAsync(1));

        var result = await Runner().RunAsync([Folder(1, "*.tmp")], [], full: false, ct: Ct);

        var folder = Assert.Single(result.Folders);
        Assert.Equal(FolderRunStatus.Synced, folder.Status);
        Assert.True(folder.FullScan); // 除外パターンが変わったので、枝刈りせずに読み直した。
        Assert.Equal(["a.txt"], await NamesAsync(1));
    }

    [Fact]
    public async Task DatabaseOfAnotherFolder_IsDiscardedAndCollectedAgain()
    {
        Write(5, "five.txt");
        Write(1, "one.txt");
        await Runner().RunAsync([Folder(5)], [], full: false, ct: Ct);

        // フォルダ 5 の DB を、フォルダ 1 の名前で置いてしまった（取り違え）。
        _factory.Delete(1);
        File.Copy(_factory.PathFor(5), _factory.PathFor(1));

        var result = await Runner().RunAsync([Folder(1), Folder(5)], [1], full: false, ct: Ct);

        Assert.Equal(FolderRunStatus.Rebuilt, Assert.Single(result.Folders).Status);
        Assert.Equal(["one.txt"], await NamesAsync(1));
        using var db = _factory.OpenForRead(1)!;
        Assert.Equal([1], await db.IndexStates.Select(s => s.SearchFolderId).ToListAsync(Ct));
    }

    [Fact]
    public async Task MissingRoot_OnTheFirstRun_CreatesAnEmptyDatabaseWithoutState()
    {
        var result = await Runner().RunAsync([Folder(1)], [], full: false, ct: Ct);

        var folder = Assert.Single(result.Folders);
        Assert.True(folder.Rebuild!.RootMissing);
        Assert.Empty(await NamesAsync(1));
        using var db = _factory.OpenForRead(1)!;
        Assert.Empty(await db.IndexStates.ToListAsync(Ct)); // 収集状態がないので、ルートが現れた次の実行は全体を読む。
    }

    [Fact]
    public async Task MissingRoot_AfterACollection_KeepsTheExistingEntries()
    {
        Write(1, "a.txt");
        await Runner().RunAsync([Folder(1)], [], full: false, ct: Ct);
        Directory.Delete(Path.Combine(_root, "share1"), recursive: true);

        var fast = await Runner().RunAsync([Folder(1)], [], full: false, ct: Ct);
        var full = await Runner().RunAsync([Folder(1)], [], full: true, ct: Ct);

        Assert.Equal(1, fast.Folders.Single().Sync!.Unchanged);
        Assert.True(full.Folders.Single().Rebuild!.RootMissing);
        Assert.Equal(["a.txt"], await NamesAsync(1));
    }

    [Fact]
    public async Task Cancelled_Throws_AndLeavesNoLockBehind()
    {
        Write(1, "a.txt");
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Runner().RunAsync([Folder(1)], [], full: false, ct: cts.Token));

        using var again = IndexerLock.TryAcquire(_factory.PathFor(1));
        Assert.NotNull(again);
    }
}
