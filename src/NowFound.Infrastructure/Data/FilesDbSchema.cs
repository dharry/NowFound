using Microsoft.EntityFrameworkCore;

namespace NowFound.Infrastructure.Data;

/// <summary>
/// files.db のスキーマを用意する。
/// files.db は件数が多く（数千万件）、索引の追加などのマイグレーションに分単位でかかることがある。
/// Web の起動を止めない（Windows サービスの開始が時間切れにならない）よう、既存の files.db へのマイグレーションは
/// Indexer の差分実行だけが行い、Web と Indexer のフル再作成は新規の files.db を作るときだけマイグレーションする。
/// </summary>
/// <remarks>
/// このため Web は、未適用のマイグレーションが残った files.db を読むことがある。
/// files.db のマイグレーションは、Web が適用前のスキーマでも動く変更（索引の追加など）に限るか、
/// そうでない変更では Web 側で適用済みかを確認すること。
/// </remarks>
public static class FilesDbSchema
{
    /// <summary>マイグレーションが 1 つも適用されていない（新規・空の）files.db のときだけマイグレーションする。</summary>
    /// <returns>マイグレーションした場合は true。</returns>
    public static async Task<bool> CreateIfNewAsync(FilesDbContext db, CancellationToken ct = default)
    {
        if ((await db.Database.GetAppliedMigrationsAsync(ct)).Any())
        {
            return false;
        }

        await db.Database.MigrateAsync(ct);
        return true;
    }
}
