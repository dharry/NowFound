using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NowFound.Application.Indexing;
using NowFound.Infrastructure.Data;
using NowFound.Infrastructure.Indexing;

namespace NowFound.Indexer;

/// <summary>フォルダ 1 つの処理の結果。</summary>
public enum FolderRunStatus
{
    /// <summary>差分更新した。</summary>
    Synced,

    /// <summary>DB を作り直した（フル走査、または DB がまだなかった）。</summary>
    Rebuilt,

    /// <summary>別の Indexer が同じ DB を処理中のため、何もしなかった。</summary>
    SkippedLocked,

    /// <summary>想定外のエラーで収集できなかった（ほかのフォルダの処理は続ける）。</summary>
    Failed,
}

/// <param name="Sync">差分更新の結果（<see cref="FolderRunStatus.Synced"/> のとき）。</param>
/// <param name="Rebuild">作り直しの結果（<see cref="FolderRunStatus.Rebuilt"/> のとき）。</param>
/// <param name="FullScan">フル走査だったか（差分更新でも、初回・設定変更ではフル走査になる）。</param>
/// <param name="Error">エラーの内容（<see cref="FolderRunStatus.Failed"/> のとき）。</param>
public sealed record FolderRunResult(
    IndexTarget Target, FolderRunStatus Status, SyncResult? Sync = null, RebuildResult? Rebuild = null, bool FullScan = false,
    Exception? Error = null);

/// <param name="RemovedDatabases">main.db にないフォルダの DB として削除した、フォルダ Id。</param>
public sealed record IndexRunResult(IReadOnlyList<FolderRunResult> Folders, IReadOnlyList<int> RemovedDatabases)
{
    /// <summary>ロック中のため処理しなかったフォルダがあるか（終了コード 4）。</summary>
    public bool AnySkipped => Folders.Any(f => f.Status == FolderRunStatus.SkippedLocked);

    /// <summary>エラーで収集できなかったフォルダがあるか（終了コード 3）。</summary>
    public bool AnyFailed => Folders.Any(f => f.Status == FolderRunStatus.Failed);
}

/// <summary>
/// 検索対象フォルダごとに、そのフォルダの DB（folder-{Id}.db）を収集する。
/// フォルダごとに DB とロックが別なので、別のフォルダを対象にした Indexer は同時に動ける。
/// </summary>
public sealed class IndexRunner(IFilesDbFactory factory, FileScanner scanner, ILoggerFactory? loggerFactory = null)
{
    private readonly ILoggerFactory _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
    private readonly ILogger _logger = (loggerFactory ?? NullLoggerFactory.Instance).CreateLogger<IndexRunner>();

    /// <summary>--folder で指定された Id のうち、main.db の検索対象フォルダにないもの。</summary>
    public static IReadOnlyList<int> FindUnknownFolders(IReadOnlyList<IndexTarget> targets, IReadOnlyList<int> folderIds) =>
        [.. folderIds.Where(id => targets.All(t => t.SearchFolderId != id))];

    /// <param name="targets">main.db のすべての検索対象フォルダ（削除されたフォルダの DB の判定に使う）。</param>
    /// <param name="onlyFolders">処理するフォルダの Id。空なら、すべて。</param>
    /// <param name="full">true なら全フォルダをフル走査（DB の作り直し）にする。</param>
    /// <param name="loadCurrentFolderIds">
    /// 最新の main.db の検索対象フォルダ Id を読む処理。実行中に追加されたフォルダの DB（別の Indexer が作成済み）を、
    /// 開始時の一覧にないだけで削除しないために、削除の直前に確認する。読めない場合は削除を見送る。省略時は確認しない。
    /// </param>
    public async Task<IndexRunResult> RunAsync(
        IReadOnlyList<IndexTarget> targets,
        IReadOnlyCollection<int> onlyFolders,
        bool full,
        Action<FolderRunResult>? onFolderCompleted = null,
        CancellationToken ct = default,
        Func<CancellationToken, Task<IReadOnlyCollection<int>>>? loadCurrentFolderIds = null)
    {
        Directory.CreateDirectory(factory.Directory);
        var selected = onlyFolders.Count == 0 ? targets : [.. targets.Where(t => onlyFolders.Contains(t.SearchFolderId))];

        List<FolderRunResult> results = [];
        foreach (var target in selected)
        {
            ct.ThrowIfCancellationRequested();
            FolderRunResult result;
            try
            {
                result = await RunFolderAsync(target, full, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // フォルダごとに DB が別なので、1 つの失敗でほかのフォルダの更新まで止めない。
                _logger.LogError(ex, "Search folder {FolderId} ({Path}) failed; continuing with the other folders.", target.SearchFolderId, target.Path);
                result = new FolderRunResult(target, FolderRunStatus.Failed, Error: ex);
            }

            results.Add(result);
            onFolderCompleted?.Invoke(result);
        }

        return new IndexRunResult(results, await RemoveDeletedFoldersAsync(targets, loadCurrentFolderIds, ct));
    }

    private async Task<FolderRunResult> RunFolderAsync(IndexTarget target, bool full, CancellationToken ct)
    {
        var id = target.SearchFolderId;
        var dbPath = factory.PathFor(id);
        using var folderLock = IndexerLock.TryAcquire(dbPath);
        if (folderLock is null)
        {
            _logger.LogWarning("Another indexer is already processing {Db}; skipping search folder {FolderId}.", dbPath, id);
            return new FolderRunResult(target, FolderRunStatus.SkippedLocked);
        }

        await DiscardIfForAnotherFolderAsync(id, ct);

        // フル走査、または DB がまだないときは、DB を作り直す（インデックスを外して一括で投入するので、差分更新より大幅に速い）。
        if (full || !factory.Exists(id))
        {
            var rebuild = await new IndexRebuilder(scanner, logger: _loggerFactory.CreateLogger<IndexRebuilder>())
                .RebuildAsync(dbPath, target, ct);

            // 作り直しでは統計情報も書き写し済みなので、WAL の切り詰めだけを行う。
            await MaintainAsync(id, analyze: false, ct);
            return new FolderRunResult(target, FolderRunStatus.Rebuilt, Rebuild: rebuild, FullScan: true);
        }

        FolderRunResult result;
        await using (var db = await factory.OpenForWriteAsync(id, ct))
        {
            var (sync, fullScan) = await new IndexSynchronizer(scanner, logger: _loggerFactory.CreateLogger<IndexSynchronizer>())
                .SyncWithModeAsync(db, target, full: false, ct);
            result = new FolderRunResult(target, FolderRunStatus.Synced, Sync: sync, FullScan: fullScan);
        }

        await MaintainAsync(id, analyze: true, ct);
        return result;
    }

    /// <summary>
    /// DB の収集状態が別のフォルダのもの（ファイルの取り違え）なら、DB を捨てる（次の収集で作り直す）。
    /// 取り違えたまま差分更新すると、別のフォルダの内容が混ざった結果になる。
    /// </summary>
    private async Task DiscardIfForAnotherFolderAsync(int folderId, CancellationToken ct)
    {
        bool mismatch;
        using (var db = factory.OpenForRead(folderId))
        {
            if (db is null)
            {
                return;
            }

            mismatch = await db.IndexStates.AnyAsync(s => s.SearchFolderId != folderId, ct);
        }

        if (mismatch)
        {
            _logger.LogWarning(
                "{Db} belongs to another search folder; discarding it and collecting search folder {FolderId} again.",
                factory.PathFor(folderId), folderId);
            factory.Delete(folderId);
        }
    }

    /// <summary>検索用の統計情報の更新と WAL の切り詰め。失敗しても収集結果は保存済みなので、警告にとどめる。</summary>
    private async Task MaintainAsync(int folderId, bool analyze, CancellationToken ct)
    {
        try
        {
            await using var db = await factory.OpenForWriteAsync(folderId, ct);
            var maintenance = await FilesDbMaintenance.RunAsync(db, analyze, ct);
            if (!maintenance.CheckpointCompleted)
            {
                _logger.LogInformation("The WAL file of {Db} could not be fully truncated because it was being read; it will be applied later.", factory.PathFor(folderId));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Maintenance (ANALYZE / WAL checkpoint) of {Db} failed", factory.PathFor(folderId));
        }
    }

    /// <summary>main.db の検索対象フォルダにない DB（Web で削除されたフォルダのもの）を削除する。別の Indexer が処理中のものは残す。</summary>
    private async Task<IReadOnlyList<int>> RemoveDeletedFoldersAsync(
        IReadOnlyList<IndexTarget> targets,
        Func<CancellationToken, Task<IReadOnlyCollection<int>>>? loadCurrentFolderIds,
        CancellationToken ct)
    {
        List<int> removed = [];
        foreach (var id in factory.ExistingFolderIds().Where(id => targets.All(t => t.SearchFolderId != id)))
        {
            var lockPath = IndexerLock.LockFilePathFor(factory.PathFor(id));
            using (var folderLock = IndexerLock.TryAcquire(factory.PathFor(id)))
            {
                if (folderLock is null)
                {
                    continue;
                }

                // ロックを取った後で最新の定義を確認する（一覧の取得後に追加されたフォルダの DB を消さない）。
                if (loadCurrentFolderIds is not null)
                {
                    IReadOnlyCollection<int> current;
                    try
                    {
                        current = await loadCurrentFolderIds(ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning(ex, "Could not re-read main.db; keeping {Db}.", factory.PathFor(id));
                        continue;
                    }

                    if (current.Contains(id))
                    {
                        continue;
                    }
                }

                factory.Delete(id);
            }

            File.Delete(lockPath);
            removed.Add(id);
            _logger.LogInformation("Removed {Db}: search folder {FolderId} no longer exists.", factory.PathFor(id), id);
        }

        return removed;
    }
}
