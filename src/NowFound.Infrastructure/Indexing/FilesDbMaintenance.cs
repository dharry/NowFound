using Microsoft.EntityFrameworkCore;
using NowFound.Infrastructure.Data;

namespace NowFound.Infrastructure.Indexing;

/// <summary>files.db の保守処理の結果。</summary>
/// <param name="CheckpointCompleted">
/// WAL の内容をすべて DB 本体へ書き戻し、WAL ファイルを 0 バイトに切り詰められた。
/// Web が読み取り中だった場合は false（書き戻せた分だけ反映され、残りは次回以降に反映される。データは失われない）。
/// </param>
public sealed record FilesDbMaintenanceResult(bool CheckpointCompleted);

/// <summary>
/// Indexer の走査後に行う files.db の保守。DB のサイズもメモリも増やさない処理だけを行う。
/// <list type="bullet">
///   <item>統計情報の更新（ANALYZE）: 検索時に SQLite が適切なインデックスと実行計画を選べるようにする。
///     統計は sqlite_stat1 表に数 KB 程度。数百万行でも時間がかからないよう、調べる行数を analysis_limit で絞る（近似値で十分）。</item>
///   <item>WAL の書き戻しと切り詰め（wal_checkpoint(TRUNCATE)）: 大量の書き込みで膨らんだ WAL ファイルを 0 バイトに戻し、
///     Web の読み取りが大きな WAL を辿って遅くなるのを防ぐ。</item>
/// </list>
/// </summary>
public static class FilesDbMaintenance
{
    /// <summary>ANALYZE がインデックスごとに調べるおおよその行数。</summary>
    public const int AnalysisLimit = 1000;

    public static Task<FilesDbMaintenanceResult> RunAsync(FilesDbContext db, CancellationToken ct = default) =>
        RunAsync(db, analyze: true, ct);

    /// <param name="analyze">false なら統計情報の更新を省き、WAL の書き戻しと切り詰めだけを行う（統計情報を作り済みのとき）。</param>
    public static async Task<FilesDbMaintenanceResult> RunAsync(FilesDbContext db, bool analyze, CancellationToken ct = default)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            var connection = db.Database.GetDbConnection();

            if (analyze)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = $"PRAGMA analysis_limit={AnalysisLimit}; ANALYZE;";
                await command.ExecuteNonQueryAsync(ct);
            }

            // 結果は 1 行（busy, WAL のページ数, 書き戻したページ数）。busy = 1 は読み取り中の接続があり完了できなかった。
            await using var checkpoint = connection.CreateCommand();
            checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            await using var reader = await checkpoint.ExecuteReaderAsync(ct);
            var completed = await reader.ReadAsync(ct) && reader.GetInt32(0) == 0;
            return new FilesDbMaintenanceResult(completed);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }
}
