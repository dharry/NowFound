using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NowFound.Application.Indexing;
using NowFound.Infrastructure.Data;

namespace NowFound.Infrastructure.Indexing;

/// <summary>フル再構築でのフォルダ 1 つ分の結果。</summary>
/// <param name="Entries">走査して新しく収集したエントリ数。</param>
/// <param name="RootMissing">ルートが存在しない（ドライブ未接続など）ため走査せず、既存の内容を残した。</param>
/// <param name="ReadErrors">読み取りエラーの件数。エラーの箇所は既存の内容を残す。</param>
public sealed record RebuildFolderResult(int Entries, bool RootMissing, int ReadErrors);

/// <param name="Entries">走査して収集したエントリ数（全フォルダ）。</param>
/// <param name="PreservedEntries">読めなかった箇所について、以前の files.db から引き継いだエントリ数。</param>
public sealed record RebuildResult(int Entries, int PreservedEntries);

/// <summary>
/// フル走査で files.db を作り直す。
/// <list type="number">
///   <item>新しい DB（files.db.rebuild）に、インデックスと FTS のトリガーを外した状態で走査結果を投入する。</item>
///   <item>投入後にインデックス・FTS・統計情報をまとめて作る（1 行ずつ更新するより大幅に速い）。</item>
///   <item>SQLite のオンラインバックアップで、完成した中身を files.db に書き写す。</item>
/// </list>
/// Web が files.db を開いたままでも、書き写しは 1 つのトランザクションで行われ、Web はその間も以前の内容で検索でき、
/// 完了と同時に新しい内容に切り替わる（WAL のため）。書き写しより前に失敗した場合、files.db には一切触れない。
/// </summary>
/// <remarks>
/// ルートが存在しないフォルダと、読み取りエラーになった箇所は、差分更新と同じく既存の内容を消さないよう、
/// 以前の files.db から該当する行を引き継ぐ。その収集状態（IndexFolderStates）も以前のものを残す。
/// </remarks>
public sealed class IndexRebuilder(FileScanner scanner, int commitInterval = 50_000, ILogger<IndexRebuilder>? logger = null)
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    /// <summary>作り直し中の DB のパス（files.db の隣）。</summary>
    public static string RebuildPathFor(string filesDbPath) => Path.GetFullPath(filesDbPath) + ".rebuild";

    public async Task<RebuildResult> RebuildAsync(
        string filesDbPath,
        IReadOnlyList<IndexTarget> targets,
        Action<IndexTarget, RebuildFolderResult>? onFolderCompleted = null,
        CancellationToken ct = default)
    {
        var livePath = Path.GetFullPath(filesDbPath);
        var rebuildPath = RebuildPathFor(livePath);
        DeleteDatabaseFiles(rebuildPath);
        try
        {
            var pageSize = await ReadPageSizeAsync(livePath, ct);
            int entries, preserved;
            await using (var db = new FilesDbContext(new DbContextOptionsBuilder<FilesDbContext>()
                .UseSqlite(ConnectionString(rebuildPath))
                .Options))
            {
                await db.Database.OpenConnectionAsync(ct);
                try
                {
                    // バックアップ先（WAL）とページサイズが違うと書き写せないため、作成前に合わせる。
                    await ExecuteAsync(db, $"PRAGMA page_size={pageSize.ToString(CultureInfo.InvariantCulture)};", ct);
                    await db.Database.MigrateAsync(ct);

                    // 作り直し中の DB は失敗したら捨てるだけなので、ジャーナルとディスク同期を省いて速くする。
                    await ExecuteAsync(db, "PRAGMA journal_mode=OFF; PRAGMA synchronous=OFF; PRAGMA cache_size=-65536;", ct);
                    var deferred = await DropIndexesAndTriggersAsync(db, ct);

                    var plan = new PreservationPlan();
                    var states = new List<(int FolderId, string Hash, DateTime ScannedAt)>();
                    var owners = new Dictionary<string, int>(StringComparer.Ordinal);
                    entries = 0;
                    await using (var session = await FilesWriteSession.BeginAsync(db, commitInterval, ct))
                    {
                        foreach (var target in targets)
                        {
                            var folder = await LoadFolderAsync(session, target, owners, plan, states, ct);
                            entries += folder.Entries;
                            onFolderCompleted?.Invoke(target, folder);
                        }

                        await session.CompleteAsync(ct);
                    }

                    await RebuildIndexesAsync(db, deferred, ct);
                    preserved = await PreserveExistingAsync(db, livePath, plan, ct);
                    await SaveStatesAsync(db, states, ct);
                    await ExecuteAsync(db, $"PRAGMA analysis_limit={FilesDbMaintenance.AnalysisLimit}; ANALYZE;", ct);
                }
                finally
                {
                    await db.Database.CloseConnectionAsync();
                }
            }

            await CopyIntoAsync(rebuildPath, livePath, ct);
            _logger.LogInformation(
                "files.db was rebuilt: {Entries} entries, {Preserved} entries kept from unreadable locations", entries, preserved);
            return new RebuildResult(entries, preserved);
        }
        finally
        {
            DeleteDatabaseFiles(rebuildPath);
        }
    }

    /// <summary>以前の files.db から引き継ぐ範囲。</summary>
    private sealed class PreservationPlan
    {
        /// <summary>フォルダ全体を引き継ぐ（ルートが存在しない）。</summary>
        public HashSet<int> WholeFolders { get; } = [];

        /// <summary>読み取りエラーのパス（その項目自身と、フォルダならその配下を引き継ぐ）。</summary>
        public List<(int FolderId, string Path)> FailedPaths { get; } = [];

        /// <summary>収集状態を以前のまま残すフォルダ。</summary>
        public HashSet<int> KeepStates { get; } = [];

        public bool IsEmpty => WholeFolders.Count == 0 && FailedPaths.Count == 0;
    }

    private async Task<RebuildFolderResult> LoadFolderAsync(
        FilesWriteSession session,
        IndexTarget target,
        Dictionary<string, int> owners,
        PreservationPlan plan,
        List<(int FolderId, string Hash, DateTime ScannedAt)> states,
        CancellationToken ct)
    {
        var folderId = target.SearchFolderId;
        if (!Directory.Exists(target.Path))
        {
            // ドライブ未接続などで誤って全削除しないよう、以前の内容をそのまま引き継ぐ。
            plan.WholeFolders.Add(folderId);
            plan.KeepStates.Add(folderId);
            return new RebuildFolderResult(0, RootMissing: true, ReadErrors: 0);
        }

        var scannedAt = DateTime.UtcNow;
        var directoryIds = new Dictionary<string, int>(StringComparer.Ordinal);
        var failedPaths = new List<string>();

        async Task<int> DirectoryIdAsync(string path)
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

            if (!owners.TryGetValue(name, out var id))
            {
                id = await session.InsertOwnerAsync(name, ct);
                owners[name] = id;
            }

            return id;
        }

        await DirectoryIdAsync(target.Path);
        var count = 0;

        // 全件のオーナーが必要なので、スキャナー側で（並列走査なら並列に）取得させる。
        foreach (var entry in scanner.Scan(target, cache: null, (path, _) => failedPaths.Add(path), includeOwners: true))
        {
            ct.ThrowIfCancellationRequested();
            if (entry.IsDirectory)
            {
                await DirectoryIdAsync(entry.FullPath);
            }

            var directoryId = await DirectoryIdAsync(entry.FolderPath);
            await session.InsertFileAsync(folderId, directoryId, entry, await OwnerIdAsync(entry.Owner), ct);
            count++;
        }

        if (failedPaths.Count == 0)
        {
            states.Add((folderId, IndexSynchronizer.ComputeSettingsHash(target), scannedAt));
        }
        else
        {
            // 差分更新と同じく、読めなかった箇所は消さず、次回に再試行させるため収集状態も更新しない。
            plan.FailedPaths.AddRange(failedPaths.Select(p => (folderId, p)));
            plan.KeepStates.Add(folderId);
            _logger.LogWarning(
                "Folder {FolderId} ({Path}) had {Count} read errors; the existing entries there are kept.",
                folderId, target.Path, failedPaths.Count);
        }

        return new RebuildFolderResult(count, RootMissing: false, ReadErrors: failedPaths.Count);
    }

    /// <summary>Files / Directories / Owners のインデックスとトリガーを外し、その定義（CREATE 文）を返す。</summary>
    private static async Task<List<(string Type, string Sql)>> DropIndexesAndTriggersAsync(FilesDbContext db, CancellationToken ct)
    {
        var connection = db.Database.GetDbConnection();
        var definitions = new List<(string Type, string Name, string Sql)>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT type, name, sql FROM sqlite_master
                WHERE type IN ('index', 'trigger') AND sql IS NOT NULL AND tbl_name IN ('Files', 'Directories', 'Owners')
                """;
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                definitions.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
            }
        }

        foreach (var (type, name, _) in definitions)
        {
            var keyword = type == "index" ? "INDEX" : "TRIGGER";
            await ExecuteAsync(db, $"DROP {keyword} \"{name.Replace("\"", "\"\"")}\";", ct);
        }

        return [.. definitions.Select(d => (d.Type, d.Sql))];
    }

    /// <summary>投入後に、インデックス → 空のフォルダ行の除去 → FTS → トリガーの順に作る。</summary>
    private static async Task RebuildIndexesAsync(FilesDbContext db, List<(string Type, string Sql)> deferred, CancellationToken ct)
    {
        foreach (var (_, sql) in deferred.Where(d => d.Type == "index"))
        {
            await ExecuteAsync(db, sql, ct);
        }

        // 差分更新と同じく、ファイルが 1 件もないフォルダの行は持たない（ファイルの中のエントリとして残るフォルダは消えない）。
        await ExecuteAsync(db, "DELETE FROM Directories WHERE NOT EXISTS (SELECT 1 FROM Files WHERE Files.DirectoryId = Directories.Id);", ct);
        await ExecuteAsync(db, "INSERT INTO FilesFts(FilesFts) VALUES('rebuild'); INSERT INTO DirectoriesFts(DirectoriesFts) VALUES('rebuild');", ct);

        // 以降（引き継ぎの行や、次回からの差分更新）は、トリガーで FTS を更新する。
        foreach (var (_, sql) in deferred.Where(d => d.Type == "trigger"))
        {
            await ExecuteAsync(db, sql, ct);
        }
    }

    /// <summary>読めなかった箇所の行を、以前の files.db から引き継ぐ。引き継いだエントリ数を返す。</summary>
    private static async Task<int> PreserveExistingAsync(FilesDbContext db, string livePath, PreservationPlan plan, CancellationToken ct)
    {
        if (plan.KeepStates.Count == 0)
        {
            return 0;
        }

        var connection = (SqliteConnection)db.Database.GetDbConnection();
        await using (var attach = connection.CreateCommand())
        {
            attach.CommandText = "ATTACH DATABASE $path AS old;";
            attach.Parameters.AddWithValue("$path", livePath);
            await attach.ExecuteNonQueryAsync(ct);
        }

        try
        {
            await ExecuteAsync(db, """
                CREATE TEMP TABLE PreserveFolders (SearchFolderId INTEGER PRIMARY KEY);
                CREATE TEMP TABLE PreserveTrees (SearchFolderId INTEGER NOT NULL, Exact TEXT NOT NULL, Lower TEXT NOT NULL, Upper TEXT NOT NULL);
                CREATE TEMP TABLE PreserveEntries (SearchFolderId INTEGER NOT NULL, DirPath TEXT NOT NULL, Name TEXT NOT NULL);
                CREATE TEMP TABLE PreservedFileIds (Id INTEGER PRIMARY KEY);
                """, ct);

            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
            await InsertRowsAsync(connection, transaction, "INSERT INTO temp.PreserveFolders VALUES ($a);", plan.WholeFolders.Select(id => new object[] { id }), ct);

            var separator = Path.DirectorySeparatorChar;
            var trees = new List<object[]>();
            var items = new List<object[]>();
            foreach (var (folderId, path) in plan.FailedPaths)
            {
                // 保存されているパスの表記（末尾の区切り文字の有無）に依らず一致させるため、両方の表記で登録する。
                var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var lower = trimmed + separator;
                var upper = trimmed + (char)(separator + 1);
                trees.Add([folderId, trimmed, lower, upper]);
                trees.Add([folderId, lower, lower, upper]);

                var parent = Path.GetDirectoryName(trimmed);
                var name = Path.GetFileName(trimmed);
                if (parent is not null && name.Length > 0)
                {
                    var parentTrimmed = parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    items.Add([folderId, parentTrimmed, name]);
                    items.Add([folderId, parentTrimmed + separator, name]);
                }
            }

            await InsertRowsAsync(connection, transaction, "INSERT INTO temp.PreserveTrees VALUES ($a, $b, $c, $d);", trees, ct);
            await InsertRowsAsync(connection, transaction, "INSERT INTO temp.PreserveEntries VALUES ($a, $b, $c);", items, ct);

            await ExecuteAsync(connection, transaction, """
                INSERT OR IGNORE INTO temp.PreservedFileIds
                SELECT f.Id FROM old.Files AS f WHERE f.SearchFolderId IN (SELECT SearchFolderId FROM temp.PreserveFolders);

                INSERT OR IGNORE INTO temp.PreservedFileIds
                SELECT f.Id FROM temp.PreserveTrees AS t
                JOIN old.Directories AS d ON d.SearchFolderId = t.SearchFolderId AND (d.Path = t.Exact OR (d.Path >= t.Lower AND d.Path < t.Upper))
                JOIN old.Files AS f ON f.DirectoryId = d.Id;

                INSERT OR IGNORE INTO temp.PreservedFileIds
                SELECT f.Id FROM temp.PreserveEntries AS e
                JOIN old.Directories AS d ON d.SearchFolderId = e.SearchFolderId AND d.Path = e.DirPath
                JOIN old.Files AS f ON f.DirectoryId = d.Id AND f.Name = e.Name;

                INSERT OR IGNORE INTO main.Owners (Name)
                SELECT DISTINCT o.Name FROM temp.PreservedFileIds AS p
                JOIN old.Files AS f ON f.Id = p.Id
                JOIN old.Owners AS o ON o.Id = f.OwnerId;

                INSERT OR IGNORE INTO main.Directories (SearchFolderId, Path)
                SELECT DISTINCT d.SearchFolderId, d.Path FROM temp.PreservedFileIds AS p
                JOIN old.Files AS f ON f.Id = p.Id
                JOIN old.Directories AS d ON d.Id = f.DirectoryId;
                """, ct);

            // 今回の走査で収集できた行（同じフォルダ・同じ名前）があれば、そちらを優先する（OR IGNORE）。
            var preserved = await ExecuteAsync(connection, transaction, """
                INSERT OR IGNORE INTO main.Files (SearchFolderId, DirectoryId, Name, IsDirectory, Size, Extension, OwnerId, ModifiedAt, CreatedAt)
                SELECT f.SearchFolderId, nd.Id, f.Name, f.IsDirectory, f.Size, f.Extension, no.Id, f.ModifiedAt, f.CreatedAt
                FROM temp.PreservedFileIds AS p
                JOIN old.Files AS f ON f.Id = p.Id
                JOIN old.Directories AS d ON d.Id = f.DirectoryId
                JOIN main.Directories AS nd ON nd.SearchFolderId = d.SearchFolderId AND nd.Path = d.Path
                LEFT JOIN old.Owners AS o ON o.Id = f.OwnerId
                LEFT JOIN main.Owners AS no ON no.Name = o.Name;
                """, ct);

            // 収集状態は以前のまま残す（次回の差分更新で、読めなかった箇所を再試行させる）。
            await InsertRowsAsync(connection, transaction, """
                INSERT INTO main.IndexFolderStates (SearchFolderId, SettingsHash, LastScanUtc, LastFullScanUtc)
                SELECT SearchFolderId, SettingsHash, LastScanUtc, LastFullScanUtc FROM old.IndexFolderStates WHERE SearchFolderId = $a;
                """, plan.KeepStates.Select(id => new object[] { id }), ct);

            await transaction.CommitAsync(ct);
            return preserved;
        }
        finally
        {
            await ExecuteAsync(db, "DETACH DATABASE old;", ct);
        }
    }

    private static async Task SaveStatesAsync(
        FilesDbContext db, List<(int FolderId, string Hash, DateTime ScannedAt)> states, CancellationToken ct)
    {
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        await InsertRowsAsync(
            connection,
            transaction,
            "INSERT INTO IndexFolderStates (SearchFolderId, SettingsHash, LastScanUtc, LastFullScanUtc) VALUES ($a, $b, $c, $c);",
            states.Select(s => new object[] { s.FolderId, s.Hash, s.ScannedAt.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture) }),
            ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>作り直した DB の中身を、SQLite のオンラインバックアップで files.db に書き写す。</summary>
    private static async Task CopyIntoAsync(string rebuildPath, string livePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var source = new SqliteConnection(ConnectionString(rebuildPath));
        await using var destination = new SqliteConnection(ConnectionString(livePath));
        await source.OpenAsync(ct);
        await destination.OpenAsync(ct);
        await using (var command = destination.CreateCommand())
        {
            // 書き写しには files.db の書き込みロックが要る（Web は読むだけなので通常は待たない）。
            command.CommandText = "PRAGMA busy_timeout=30000;";
            await command.ExecuteNonQueryAsync(ct);
        }

        source.BackupDatabase(destination);
    }

    private static async Task<long> ReadPageSizeAsync(string livePath, CancellationToken ct)
    {
        await using var connection = new SqliteConnection(ConnectionString(livePath));
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA page_size;";
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    private static string ConnectionString(string path) =>
        new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();

    private static void DeleteDatabaseFiles(string path)
    {
        foreach (var suffix in new[] { string.Empty, "-journal", "-wal", "-shm" })
        {
            File.Delete(path + suffix);
        }
    }

    private static Task ExecuteAsync(FilesDbContext db, string sql, CancellationToken ct) =>
        ExecuteAsync((SqliteConnection)db.Database.GetDbConnection(), null, sql, ct);

    /// <summary>SQL を実行し、影響を受けた行数（複数の文なら合計）を返す。</summary>
    private static async Task<int> ExecuteAsync(SqliteConnection connection, SqliteTransaction? transaction, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        return await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task InsertRowsAsync(
        SqliteConnection connection, SqliteTransaction transaction, string sql, IEnumerable<object[]> rows, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        string[] names = ["$a", "$b", "$c", "$d"];
        foreach (var row in rows)
        {
            command.Parameters.Clear();
            for (var i = 0; i < row.Length; i++)
            {
                command.Parameters.AddWithValue(names[i], row[i]);
            }

            await command.ExecuteNonQueryAsync(ct);
        }
    }
}
