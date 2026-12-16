using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NowFound.Application.Information;
using NowFound.Infrastructure.Data;

namespace NowFound.Infrastructure.Information;

/// <summary>稼働ホスト・.NET・各 DB の情報を集める。DB への問い合わせは軽い読み取り（バージョン取得と COUNT）だけ。</summary>
public sealed class HostInfoService(AppDbContext mainDb, OperationLogDbContext operationLogDb, IFilesDbFactory files) : IHostInfoService
{
    public BasicHostInfo GetBasic() => new(Environment.MachineName, CollectRuntime());

    public async Task<HostInfo> GetAsync(CancellationToken ct = default)
    {
        var databases = new List<DatabaseSummary>
        {
            await DescribeAsync("main", mainDb, useStatistics: false, ct),
            await DescribeAsync("ope", operationLogDb, useStatistics: false, ct),
        };

        // ファイル情報の DB は検索対象フォルダごとに 1 つ。main.db にあるフォルダの分だけを、Id の順に出す。
        var folders = await mainDb.SearchFolders.AsNoTracking().OrderBy(f => f.Id).Select(f => new { f.Id, f.Name }).ToListAsync(ct);
        foreach (var folder in folders)
        {
            databases.Add(await DescribeFolderAsync(folder.Id, folder.Name, ct));
        }

        return new HostInfo(CollectHost(), CollectRuntime(), databases);
    }

    public async Task<DateTime?> GetFilesUpdatedAsync(string userId, bool isAdmin, CancellationToken ct = default)
    {
        var folders = isAdmin
            ? mainDb.SearchFolders.AsNoTracking()
            : mainDb.SearchFolders.AsNoTracking().Where(f =>
                f.GroupSearchFolders.Any(gs => gs.Group!.UserGroups.Any(ug => ug.UserId == userId)));
        var folderIds = await folders.Select(f => f.Id).ToListAsync(ct);

        DateTime? latest = null;
        foreach (var id in folderIds)
        {
            using var db = files.OpenForRead(id);
            if (db is null)
            {
                continue;
            }

            var scanned = await db.IndexStates.AsNoTracking().MaxAsync(s => (DateTime?)s.LastScanUtc, ct);
            if (scanned is { } value && (latest is null || value > latest))
            {
                latest = value;
            }
        }

        return latest;
    }

    public static HostSummary CollectHost() => new(
        Environment.MachineName,
        RuntimeInformation.OSDescription,
        RuntimeInformation.OSArchitecture.ToString(),
        ReadCpuName(),
        Environment.ProcessorCount,
        GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
        Environment.WorkingSet);

    public static RuntimeSummary CollectRuntime() => new(
        RuntimeInformation.FrameworkDescription,
        Environment.Version.ToString(),
        RuntimeInformation.ProcessArchitecture.ToString());

    /// <summary>/proc/cpuinfo の行から CPU 名（先頭の "model name"）を取り出す。無ければ <c>null</c>。</summary>
    public static string? ParseCpuName(IEnumerable<string> cpuInfoLines)
    {
        foreach (var line in cpuInfoLines)
        {
            var separator = line.IndexOf(':');
            if (separator > 0 && line[..separator].Trim().Equals("model name", StringComparison.OrdinalIgnoreCase))
            {
                var name = line[(separator + 1)..].Trim();
                return name.Length > 0 ? name : null;
            }
        }

        return null;
    }

    private static string? ReadCpuName()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
                return (key?.GetValue("ProcessorNameString") as string)?.Trim();
            }

            if (OperatingSystem.IsLinux() && File.Exists("/proc/cpuinfo"))
            {
                return ParseCpuName(File.ReadLines("/proc/cpuinfo"));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // CPU 名は参考情報。取れなくても画面全体は表示する。
        }

        return null;
    }

    /// <param name="useStatistics">
    /// 行数を統計情報（sqlite_stat1）から読む。統計のないテーブル（ANALYZE 前など）は COUNT(*) で数える。
    /// </param>
    private async Task<DatabaseSummary> DescribeFolderAsync(int folderId, string folderName, CancellationToken ct)
    {
        using var db = files.OpenForRead(folderId);
        if (db is null)
        {
            return new DatabaseSummary("files", "SQLite", null, files.PathFor(folderId), null, [], Label: folderName, NotIndexed: true);
        }

        // 件数は数千万件になり、COUNT(*) は索引を丸ごと読む（2,000 万件で約 270 MB）。ディスクから読むと数秒かかるため、
        // 書き込む唯一のプロセスである Indexer が収集の最後に ANALYZE で記録した行数（sqlite_stat1）を使う。
        var summary = await DescribeAsync("files", db, useStatistics: true, ct);
        var scanned = await db.IndexStates.AsNoTracking().MaxAsync(s => (DateTime?)s.LastScanUtc, ct);
        return summary with { Label = folderName, LastScanUtc = scanned };
    }

    private static async Task<DatabaseSummary> DescribeAsync(string name, DbContext db, bool useStatistics, CancellationToken ct)
    {
        var provider = db.Database.ProviderName ?? string.Empty;
        string? path = null;
        long? size = null;
        string? version = null;
        List<TableCount> tables = [];

        if (db.Database.GetConnectionString() is { } connectionString)
        {
            var dataSource = new SqliteConnectionStringBuilder(connectionString).DataSource;
            if (!string.IsNullOrWhiteSpace(dataSource) && !dataSource.Equals(":memory:", StringComparison.OrdinalIgnoreCase))
            {
                path = Path.GetFullPath(dataSource);
                size = SizeOnDisk(path);
            }
        }

        var connection = db.Database.GetDbConnection();
        var wasClosed = connection.State != System.Data.ConnectionState.Open;
        if (wasClosed)
        {
            await db.Database.OpenConnectionAsync(ct);
        }

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT sqlite_version()";
            version = (await command.ExecuteScalarAsync(ct))?.ToString();

            var statistics = useStatistics ? await ReadStatisticsRowCountsAsync(command, ct) : [];

            // 統計がなければ COUNT(*) で DB 側に集計させる。テーブル名は EF のモデル由来（利用者の入力ではない）。
            foreach (var table in db.Model.GetEntityTypes().Select(e => e.GetTableName()).OfType<string>().Distinct().Order())
            {
                if (statistics.TryGetValue(table, out var rows))
                {
                    tables.Add(new TableCount(table, rows, FromStatistics: true));
                    continue;
                }

                command.CommandText = $"SELECT COUNT(*) FROM \"{table}\"";
                tables.Add(new TableCount(table, Convert.ToInt64(await command.ExecuteScalarAsync(ct))));
            }
        }
        finally
        {
            if (wasClosed)
            {
                await db.Database.CloseConnectionAsync();
            }
        }

        return new DatabaseSummary(name, DisplayProvider(provider), version, path, size, tables);
    }

    /// <summary>
    /// sqlite_stat1 に記録されたテーブルごとの行数（stat 列の先頭の数）。ANALYZE が一度も実行されていなければ空。
    /// 1 つのテーブルに索引ごとの行があり、通常の索引の先頭の数はテーブルの行数。部分索引は一部の行しか数えないので、最大の数を使う。
    /// </summary>
    private static async Task<Dictionary<string, long>> ReadStatisticsRowCountsAsync(
        System.Data.Common.DbCommand command, CancellationToken ct)
    {
        var counts = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'sqlite_stat1'";
        if (Convert.ToInt64(await command.ExecuteScalarAsync(ct)) == 0)
        {
            return counts;
        }

        command.CommandText = "SELECT tbl, stat FROM sqlite_stat1";
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (reader.IsDBNull(0) || reader.IsDBNull(1))
            {
                continue;
            }

            var stat = reader.GetString(1);
            var end = stat.IndexOf(' ');
            if (long.TryParse(end < 0 ? stat : stat[..end], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var rows))
            {
                var table = reader.GetString(0);

                // 部分索引（WHERE 付き）の行は、その条件に合う行数しか持たない。表全体の行数は、索引ごとの数の最大。
                counts[table] = counts.TryGetValue(table, out var known) ? Math.Max(known, rows) : rows;
            }
        }

        return counts;
    }

    private static string DisplayProvider(string provider) =>
        provider.EndsWith("Sqlite", StringComparison.OrdinalIgnoreCase) ? "SQLite" : provider;

    /// <summary>DB 本体と WAL / SHM の合計サイズ。ファイルが無ければ <c>null</c>。</summary>
    private static long? SizeOnDisk(string path)
    {
        long? total = null;
        foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
        {
            var file = new FileInfo(path + suffix);
            if (file.Exists)
            {
                total = (total ?? 0) + file.Length;
            }
        }

        return total;
    }
}
