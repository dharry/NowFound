using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NowFound.Application.Indexing;
using NowFound.Domain.Entities;
using NowFound.Infrastructure.Data;

namespace NowFound.Infrastructure.Indexing;

/// <summary>
/// main.db の定義に基づいて走査し、files.db を差分更新する。
/// 既定は高速モード（前回と更新日時が同じディレクトリは読み直さず、オーナーは変更分だけ取得）。
/// フルモードは全件を走査し、オーナーの変更も検出する。
/// </summary>
/// <param name="batchSize">走査中の書き込みをコミットする間隔（件数）。</param>
public class IndexSynchronizer(FileScanner scanner, int batchSize = 5000, TimeSpan? racyWindow = null, ILogger<IndexSynchronizer>? logger = null)
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    /// <summary>
    /// 前回の走査開始より、この時間以内に更新されたディレクトリは「変化なし」と見なさず読み直す。
    /// ディレクトリの更新日時は時計の刻み（十数ミリ秒〜）でしか進まないため、走査の直後に起きた変更が
    /// 同じ時刻に見えて検出できなくなることがある（git の racy 問題と同じ）。
    /// </summary>
    private readonly TimeSpan _racyWindow = racyWindow ?? TimeSpan.FromSeconds(2);

    /// <summary>main.db から収集対象の定義を読み込む。</summary>
    public static async Task<IReadOnlyList<IndexTarget>> LoadTargetsAsync(AppDbContext mainDb, CancellationToken ct = default) =>
        await mainDb.SearchFolders
            .AsNoTracking()
            .Select(f => new IndexTarget(
                f.Id,
                f.Path,
                f.ExcludeHidden,
                f.ExcludePatterns.Select(p => p.Pattern).ToList()))
            .ToListAsync(ct);

    /// <param name="full">true なら全フォルダをフル走査する。</param>
    /// <param name="onFolderCompleted">フォルダごとの完了通知（対象, 結果, フル走査だったか）。</param>
    public async Task<SyncResult> SyncAllAsync(
        FilesDbContext filesDb,
        IReadOnlyList<IndexTarget> targets,
        bool full = false,
        Action<IndexTarget, SyncResult, bool>? onFolderCompleted = null,
        CancellationToken ct = default)
    {
        var result = SyncResult.Empty;

        // 定義から外れた（削除された）フォルダの情報を除去する。ファイルを先に消してからフォルダを消す。
        var activeIds = targets.Select(t => t.SearchFolderId).ToList();
        var removedFolders = await filesDb.Files
            .Where(f => !activeIds.Contains(f.SearchFolderId))
            .ExecuteDeleteAsync(ct);
        await filesDb.Directories
            .Where(d => !activeIds.Contains(d.SearchFolderId))
            .ExecuteDeleteAsync(ct);
        await filesDb.IndexFolderStates
            .Where(s => !activeIds.Contains(s.SearchFolderId))
            .ExecuteDeleteAsync(ct);
        result += new SyncResult(0, 0, removedFolders, 0);

        foreach (var target in targets)
        {
            var (folderResult, fullScan) = await SyncCoreAsync(filesDb, target, full, ct);
            onFolderCompleted?.Invoke(target, folderResult, fullScan);
            result += folderResult;
        }

        return result;
    }

    public async Task<SyncResult> SyncAsync(
        FilesDbContext filesDb, IndexTarget target, bool full = false, CancellationToken ct = default) =>
        (await SyncCoreAsync(filesDb, target, full, ct)).Result;

    private async Task<(SyncResult Result, bool FullScan)> SyncCoreAsync(
        FilesDbContext filesDb, IndexTarget target, bool full, CancellationToken ct)
    {
        var folderId = target.SearchFolderId;

        // ルートが存在しない場合（ドライブ未接続など）は、誤って全削除しないよう何もしない。
        if (!Directory.Exists(target.Path))
        {
            var existingCount = await filesDb.Files.CountAsync(f => f.SearchFolderId == folderId, ct);
            return (new SyncResult(0, 0, 0, existingCount), full);
        }

        // フォルダパスとオーナー名は別表に 1 回だけ保存している。
        var directoryIds = await filesDb.Directories.AsNoTracking()
            .Where(d => d.SearchFolderId == folderId)
            .ToDictionaryAsync(d => d.Path, d => d.Id, StringComparer.Ordinal, ct);
        var owners = await OwnerCache.LoadAsync(filesDb, ct);

        // 前回と収集設定が変わった場合（除外パターンの変更など）は、枝刈りすると古い結果が残るためフル走査にする。
        var settingsHash = ComputeSettingsHash(target);
        var state = await filesDb.IndexFolderStates.AsNoTracking()
            .SingleOrDefaultAsync(s => s.SearchFolderId == folderId, ct);
        var fullScan = full || state is null || state.SettingsHash != settingsHash;

        var scanStartedAt = DateTime.UtcNow;

        // 【メモリ最適化】全ファイルではなく、ディレクトリ（IsDirectory == true）のみをロードして枝刈りキャッシュを構築
        var cache = fullScan
            ? null
            : await LoadDirectoryScanCacheAsync(filesDb, folderId, directoryIds, state!.LastScanUtc - _racyWindow, ct);

        int added = 0, updated = 0, unchanged = 0, removed = 0;
        var failedPaths = new HashSet<string>(StringComparer.Ordinal);
        var failedDirectories = new HashSet<string>(StringComparer.Ordinal);
        var visitedDirectoryIds = new HashSet<int>();
        var folderOpenedDirectoryIds = new HashSet<int>();

        // 走査中の書き込み（フォルダ・オーナー・ファイルの追加／更新／削除）は、プリペアド SQL で 1 つのトランザクションに書き、
        // batchSize 件ごとにコミットする。
        await using (var session = await FilesWriteSession.BeginAsync(filesDb, batchSize, ct))
        {
            async Task<int> EnsureDirectoryAsync(string path)
            {
                if (!directoryIds.TryGetValue(path, out var id))
                {
                    id = await session.InsertDirectoryAsync(folderId, path, ct);
                    directoryIds[path] = id;
                }

                return id;
            }

            async Task<int?> OwnerIdAsync(string? name)
            {
                if (name is null)
                {
                    return null;
                }

                if (owners.IdOf(name) is { } known)
                {
                    return known;
                }

                var id = await session.InsertOwnerAsync(name, ct);
                owners.Add(name, id);
                return id;
            }

            async Task<Dictionary<string, ExistingFileEntry>> LoadFolderFilesAsync(int dirId)
            {
                var rows = await session.LoadFolderFilesAsync(dirId, ct);
                var dict = new Dictionary<string, ExistingFileEntry>(rows.Count, StringComparer.Ordinal);
                foreach (var r in rows)
                {
                    dict[r.Name] = new ExistingFileEntry(
                        r.Id, r.IsDirectory, r.Size, owners.NameOf(r.OwnerId), r.ModifiedAt, r.CreatedAt);
                }

                return dict;
            }

            // ルートディレクトリは存在するため、ルートの DirectoryId は生存として記録し、初期フォルダとして開く。
            var currentDirId = await EnsureDirectoryAsync(target.Path);
            visitedDirectoryIds.Add(currentDirId);
            folderOpenedDirectoryIds.Add(currentDirId);
            string? currentFolderPath = target.Path;
            Dictionary<string, ExistingFileEntry>? currentFolderFiles = await LoadFolderFilesAsync(currentDirId);

            // フォルダ切り替え時の確定処理: 今回走査されなかった（削除された）直下のエントリを削除する。
            async Task CloseCurrentFolderAsync()
            {
                if (currentFolderPath is null || currentFolderFiles is null)
                {
                    return;
                }

                foreach (var (name, oldEntry) in currentFolderFiles)
                {
                    if (!failedPaths.Contains(FilePaths.Combine(currentFolderPath, name)))
                    {
                        await session.DeleteFileAsync(oldEntry.Id, ct);
                        removed++;
                    }
                }

                currentFolderFiles = null;
            }

            // フル走査は全件のオーナーが必要なので、スキャナー側で（並列走査なら並列に）取得させる。
            // 高速モードは新規・変更分だけを、ここで後から取得する。
            foreach (var scanned in scanner.Scan(
                target,
                cache,
                (path, ex) =>
                {
                    failedPaths.Add(path);
                    if (Directory.Exists(path) || directoryIds.ContainsKey(path))
                    {
                        failedDirectories.Add(path);
                    }
                },
                includeOwners: fullScan))
            {
                ct.ThrowIfCancellationRequested();

                // サブディレクトリ自体がスキャンされた場合、その DirectoryId も生存としてマーク
                if (scanned.IsDirectory)
                {
                    visitedDirectoryIds.Add(await EnsureDirectoryAsync(scanned.FullPath));
                }

                // フォルダが変わった場合、前のフォルダの直下削除エントリを確定し、新フォルダの直下エントリをロード
                if (scanned.FolderPath != currentFolderPath)
                {
                    await CloseCurrentFolderAsync();

                    currentFolderPath = scanned.FolderPath;
                    currentDirId = await EnsureDirectoryAsync(currentFolderPath);
                    visitedDirectoryIds.Add(currentDirId);
                    folderOpenedDirectoryIds.Add(currentDirId);
                    currentFolderFiles = await LoadFolderFilesAsync(currentDirId);
                }

                if (currentFolderFiles is null || !currentFolderFiles.Remove(scanned.Name, out var old))
                {
                    var entry = WithOwner(scanned);
                    await session.InsertFileAsync(folderId, currentDirId, entry, await OwnerIdAsync(entry.Owner), ct);
                    added++;
                    continue;
                }

                var changed = IsChanged(old, scanned);
                var current = scanned;
                if (fullScan)
                {
                    // フルモードはオーナーも取得して比較する（オーナーのみの変更も反映）。
                    current = WithOwner(scanned);
                    changed |= old.Owner != current.Owner;
                }
                else if (changed)
                {
                    current = WithOwner(scanned);
                }

                if (changed)
                {
                    await session.UpdateFileAsync(old.Id, current, await OwnerIdAsync(current.Owner), ct);
                    updated++;
                }
                else
                {
                    unchanged++;
                }
            }

            // 走査完了: 最後のフォルダを確定して、残りをコミットする。
            await CloseCurrentFolderAsync();
            await session.CompleteAsync(ct);
        }

        // 読み直しを省いたディレクトリ直下、および読み取りエラーのディレクトリ配下の DirectoryId を保護対象に追加
        // 配下かどうかは親を順にたどって判定する（全フォルダ × エラーのフォルダ数の前方一致比較を避ける）。
        var skipped = cache?.SkippedDirectories ?? [];
        var failedTrees = new DirectoryTreeSet(failedDirectories);
        foreach (var (path, id) in directoryIds)
        {
            if (skipped.Contains(path) || failedTrees.ContainsSelfOrAncestor(path))
            {
                visitedDirectoryIds.Add(id);
                folderOpenedDirectoryIds.Add(id);
            }
        }

        // 生存しているが中身が空だったディレクトリ直下に残っている古いファイルを TEMP TABLE で一括削除
        var emptyVisitedDirIds = visitedDirectoryIds.Except(folderOpenedDirectoryIds).ToList();
        if (emptyVisitedDirIds.Count > 0)
        {
            var cleanedEmptyFiles = await DeleteFilesByDirectoryIdsAsync(filesDb, folderId, emptyVisitedDirIds, ct);
            removed += cleanedEmptyFiles;
        }

        // スキャンで訪問されなかった孤立ディレクトリ（フォルダごと削除されたツリー）配下のファイルを TEMP TABLE で一括削除
        var deletedDirIds = directoryIds.Values.Except(visitedDirectoryIds).ToList();
        if (deletedDirIds.Count > 0)
        {
            var orphanedFileCount = await DeleteOrphanedDirectoriesAsync(filesDb, folderId, deletedDirIds, ct);
            removed += orphanedFileCount;
        }

        if (removed > 0)
        {
            // ファイルが 1 件もなくなったフォルダの行を消す（ファイルを先に消してから）。
            await filesDb.Directories
                .Where(d => d.SearchFolderId == folderId && !filesDb.Files.Any(f => f.DirectoryId == d.Id))
                .ExecuteDeleteAsync(ct);
        }

        // 走査中に読み取りエラーが1件でも発生した場合は、次回走査で再試行させるため状態キャッシュ（LastScanUtc）を更新しない。
        if (failedPaths.Count == 0 && failedDirectories.Count == 0)
        {
            await SaveStateAsync(filesDb, folderId, settingsHash, fullScan, state, scanStartedAt, ct);
        }
        else
        {
            _logger.LogWarning(
                "検索対象フォルダ {FolderId} ({Path}) の走査中に {Count} 件の読み取りエラーが発生したため、状態キャッシュの更新を抑制しました。",
                folderId, target.Path, failedPaths.Count + failedDirectories.Count);
        }

        return (new SyncResult(added, updated, removed, unchanged, skipped.Count), fullScan);
    }

    private static async Task<DirectoryScanCache> LoadDirectoryScanCacheAsync(
        FilesDbContext db, int folderId, Dictionary<string, int> directoryIds, DateTime trustedBeforeUtc, CancellationToken ct)
    {
        var pathById = directoryIds.ToDictionary(kv => kv.Value, kv => kv.Key);

        // ディレクトリ（IsDirectory == true）のみを読み込み、メモリ消費を数MBに抑制する
        var dirRows = await db.Files.AsNoTracking()
            .Where(f => f.SearchFolderId == folderId && f.IsDirectory)
            .Select(f => new { f.DirectoryId, f.Name, f.ModifiedAt })
            .ToListAsync(ct);

        var dirEntries = new List<(string Path, DateTime ModifiedAt, string ParentPath)>(dirRows.Count);
        foreach (var r in dirRows)
        {
            if (pathById.TryGetValue(r.DirectoryId, out var parentPath))
            {
                var fullPath = FilePaths.Combine(parentPath, r.Name);
                dirEntries.Add((fullPath, r.ModifiedAt, parentPath));
            }
        }

        return new DirectoryScanCache(dirEntries, trustedBeforeUtc);
    }

    /// <summary>オーナーを付ける。スキャナーで取得済みならそのまま使う。</summary>
    private ScannedEntry WithOwner(ScannedEntry entry) =>
        entry.OwnerResolved ? entry : entry with { Owner = scanner.GetOwner(entry.FullPath, entry.IsDirectory), OwnerResolved = true };

    private static bool IsChanged(ExistingFileEntry old, ScannedEntry now) =>
        old.IsDirectory != now.IsDirectory || old.Size != now.Size || old.ModifiedAt != now.ModifiedAt || old.CreatedAt != now.CreatedAt;

    /// <summary>収集結果に影響する設定（パス・隠し除外・除外パターン）のハッシュ。</summary>
    internal static string ComputeSettingsHash(IndexTarget target)
    {
        var text = string.Join(
            '\n',
            [target.Path, target.ExcludeHidden.ToString(), .. target.ExcludePatterns.Order(StringComparer.Ordinal)]);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    /// <param name="scanStartedAt">LastScanUtc には終了時刻ではなく「開始時刻」を記録する（racy window の基準になるため）。</param>
    private static async Task SaveStateAsync(
        FilesDbContext db, int folderId, string hash, bool fullScan, IndexFolderState? previous, DateTime scanStartedAt, CancellationToken ct)
    {
        var now = scanStartedAt;
        var lastFull = fullScan ? now : previous?.LastFullScanUtc ?? now;

        var updatedRows = await db.IndexFolderStates.Where(s => s.SearchFolderId == folderId)
            .ExecuteUpdateAsync(set => set
                .SetProperty(s => s.SettingsHash, hash)
                .SetProperty(s => s.LastScanUtc, now)
                .SetProperty(s => s.LastFullScanUtc, lastFull), ct);
        if (updatedRows == 0)
        {
            db.IndexFolderStates.Add(new IndexFolderState
            {
                SearchFolderId = folderId, SettingsHash = hash, LastScanUtc = now, LastFullScanUtc = lastFull,
            });
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
        }
    }

    private static async Task<int> DeleteFilesByDirectoryIdsAsync(
        FilesDbContext db, int folderId, List<int> dirIds, CancellationToken ct)
    {
        if (dirIds.Count == 0)
        {
            return 0;
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var connection = (Microsoft.Data.Sqlite.SqliteConnection)db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync(ct);
        }

        var sqliteTx = (Microsoft.Data.Sqlite.SqliteTransaction?)tx.GetDbTransaction();

        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = sqliteTx;
            cmd.CommandText = @"
CREATE TEMP TABLE IF NOT EXISTS TempEmptyDirIds (Id INTEGER PRIMARY KEY);
DELETE FROM TempEmptyDirIds;";
            await cmd.ExecuteNonQueryAsync(ct);
        }

        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = sqliteTx;
            cmd.CommandText = "INSERT INTO TempEmptyDirIds (Id) VALUES ($id);";
            var pId = cmd.Parameters.Add("$id", Microsoft.Data.Sqlite.SqliteType.Integer);
            cmd.Prepare();

            foreach (var id in dirIds)
            {
                pId.Value = id;
                await cmd.ExecuteNonQueryAsync(ct);
            }
        }

        int deletedCount = 0;
        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = sqliteTx;
            cmd.CommandText = @"
DELETE FROM Files
WHERE SearchFolderId = $folderId
  AND DirectoryId IN (SELECT Id FROM TempEmptyDirIds);";
            cmd.Parameters.AddWithValue("$folderId", folderId);
            deletedCount = await cmd.ExecuteNonQueryAsync(ct);
        }

        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = sqliteTx;
            cmd.CommandText = "DROP TABLE IF EXISTS TempEmptyDirIds;";
            await cmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return deletedCount;
    }

    private static async Task<int> DeleteOrphanedDirectoriesAsync(
        FilesDbContext db, int folderId, List<int> deletedDirIds, CancellationToken ct)
    {
        if (deletedDirIds.Count == 0)
        {
            return 0;
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var connection = (Microsoft.Data.Sqlite.SqliteConnection)db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync(ct);
        }

        var sqliteTx = (Microsoft.Data.Sqlite.SqliteTransaction?)tx.GetDbTransaction();

        // 1. TEMP TABLE を作成
        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = sqliteTx;
            cmd.CommandText = @"
CREATE TEMP TABLE IF NOT EXISTS TempDeletedDirIds (Id INTEGER PRIMARY KEY);
DELETE FROM TempDeletedDirIds;";
            await cmd.ExecuteNonQueryAsync(ct);
        }

        // 2. 削除対象の DirectoryId をバッチ挿入
        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = sqliteTx;
            cmd.CommandText = "INSERT INTO TempDeletedDirIds (Id) VALUES ($id);";
            var pId = cmd.Parameters.Add("$id", Microsoft.Data.Sqlite.SqliteType.Integer);
            cmd.Prepare();

            foreach (var id in deletedDirIds)
            {
                pId.Value = id;
                await cmd.ExecuteNonQueryAsync(ct);
            }
        }

        // 3. 孤立ディレクトリ配下のファイルを一括削除
        int deletedFileCount = 0;
        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = sqliteTx;
            cmd.CommandText = @"
DELETE FROM Files
WHERE SearchFolderId = $folderId
  AND DirectoryId IN (SELECT Id FROM TempDeletedDirIds);";
            cmd.Parameters.AddWithValue("$folderId", folderId);
            deletedFileCount = await cmd.ExecuteNonQueryAsync(ct);
        }

        // 4. 孤立ディレクトリ自体を一括削除
        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = sqliteTx;
            cmd.CommandText = @"
DELETE FROM Directories
WHERE SearchFolderId = $folderId
  AND Id IN (SELECT Id FROM TempDeletedDirIds);";
            cmd.Parameters.AddWithValue("$folderId", folderId);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        // 5. TEMP TABLE を破棄
        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = sqliteTx;
            cmd.CommandText = "DROP TABLE IF EXISTS TempDeletedDirIds;";
            await cmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return deletedFileCount;
    }

    private sealed record ExistingFileEntry(
        long Id, bool IsDirectory, long? Size, string? Owner, DateTime ModifiedAt, DateTime CreatedAt);

    /// <summary>オーナー名と ID の対応（Owners 表の内容）。新しい名前は書き込みセッションで追加してから登録する。</summary>
    private sealed class OwnerCache
    {
        private readonly Dictionary<string, int> _idByName;
        private readonly Dictionary<int, string> _nameById;

        private OwnerCache(Dictionary<string, int> idByName)
        {
            _idByName = idByName;
            _nameById = idByName.ToDictionary(kv => kv.Value, kv => kv.Key);
        }

        public static async Task<OwnerCache> LoadAsync(FilesDbContext db, CancellationToken ct) =>
            new(await db.Owners.AsNoTracking().ToDictionaryAsync(o => o.Name, o => o.Id, StringComparer.Ordinal, ct));

        public string? NameOf(int? id) => id is { } value && _nameById.TryGetValue(value, out var name) ? name : null;

        public int? IdOf(string? name) => name is not null && _idByName.TryGetValue(name, out var id) ? id : null;

        public void Add(string name, int id)
        {
            _idByName[name] = id;
            _nameById[id] = name;
        }
    }

    /// <summary>
    /// 前回の files.db の内容に基づく枝刈り。ディレクトリ（IsDirectory == true）のみを保持する軽量キャッシュ。
    /// 並列走査で複数スレッドから呼ばれる。参照用の辞書は作成後に変更しないので、書き込みのある SkippedDirectories だけロックする。
    /// </summary>
    private sealed class DirectoryScanCache : IScanCache
    {
        private readonly Dictionary<string, DateTime> _dirMtimeByPath;
        private readonly ILookup<string, string> _subdirsByParentPath;
        private readonly DateTime _trustedBeforeUtc;

        public DirectoryScanCache(
            IEnumerable<(string Path, DateTime ModifiedAt, string ParentPath)> dirEntries,
            DateTime trustedBeforeUtc)
        {
            _trustedBeforeUtc = trustedBeforeUtc;
            var list = dirEntries.ToList();
            _dirMtimeByPath = list.ToDictionary(d => d.Path, d => d.ModifiedAt, StringComparer.Ordinal);
            _subdirsByParentPath = list.ToLookup(d => d.ParentPath, d => d.Path, StringComparer.Ordinal);
        }

        private readonly Lock _skippedLock = new();

        /// <summary>読み直しを省いたディレクトリ。走査の完了後に読むこと。</summary>
        public HashSet<string> SkippedDirectories { get; } = new(StringComparer.Ordinal);

        public int SkippedEntryCount => 0;

        public bool TryGetUnchanged(string directoryPath, DateTime lastWriteUtc, out IReadOnlyList<string> knownSubdirectories)
        {
            if (!_dirMtimeByPath.TryGetValue(directoryPath, out var modAt)
                || modAt != lastWriteUtc
                || modAt >= _trustedBeforeUtc)
            {
                knownSubdirectories = [];
                return false;
            }

            lock (_skippedLock)
            {
                SkippedDirectories.Add(directoryPath);
            }

            knownSubdirectories = [.. _subdirsByParentPath[directoryPath]];
            return true;
        }
    }
}
