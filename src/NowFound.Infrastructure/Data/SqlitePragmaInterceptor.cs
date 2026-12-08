using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace NowFound.Infrastructure.Data;

/// <summary>SQLite 接続時に WAL / busy_timeout / synchronous（指定時は mmap_size も）を設定する。</summary>
/// <param name="mmapSizeBytes">
/// 0 より大きければ <c>PRAGMA mmap_size</c> を設定する（DB ファイルをメモリに割り当てて読む）。
/// プロセスが独自に確保するメモリは増えず、読んだページは OS のファイルキャッシュとして扱われる。DB のサイズも変わらない。
/// 読み取りの多い files.db（Web の検索）向け。負の値は 0（無効）として扱う。
/// </param>
public class SqlitePragmaInterceptor(long mmapSizeBytes = 0) : DbConnectionInterceptor
{
    // busy_timeout を最初に設定する。journal_mode=WAL への切り替えはロックを要するため、
    // 先に実行すると、新規 DB への同時アクセスで待たずに「database is locked」になり得る。
    private const string BasePragmas = "PRAGMA busy_timeout=5000; PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;";

    private readonly string _pragmas = mmapSizeBytes > 0
        ? $"{BasePragmas} PRAGMA mmap_size={mmapSizeBytes.ToString(System.Globalization.CultureInfo.InvariantCulture)};"
        : BasePragmas;

    /// <summary>設定する mmap_size（バイト）。0 は設定しない。</summary>
    public long MmapSizeBytes { get; } = Math.Max(0, mmapSizeBytes);

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        using var command = connection.CreateCommand();
        command.CommandText = _pragmas;
        command.ExecuteNonQuery();
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = _pragmas;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
