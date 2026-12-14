using Microsoft.Data.Sqlite;

namespace NowFound.UnitTests;

internal static class SqliteTestCleanup
{
    /// <summary>
    /// 指定した DB の接続プールだけを閉じて、ファイルを削除できるようにする。
    /// SqliteConnection.ClearAllPools() はプロセス全体のプールを閉じるため、並列で動く他のテストが
    /// 使用中の接続まで破棄してしまう（「SafeHandle が破棄されている」「database is locked」の原因になる）。
    /// </summary>
    public static void ReleasePool(string dbPath)
    {
        using var connection = new SqliteConnection($"Data Source={dbPath}");
        SqliteConnection.ClearPool(connection);
    }

    public static void DeleteDatabase(string dbPath)
    {
        ReleasePool(dbPath);
        foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
        {
            File.Delete(dbPath + suffix);
        }
    }

    /// <summary>
    /// 検索対象フォルダごとの DB（<see cref="NowFound.Infrastructure.Data.FilesDbFactory"/> が開くもの）の接続プールだけを閉じる。
    /// 開き方（読み取り用 / 書き込み用）ごとに別のプールになるので、両方を閉じる。ほかのテストの接続は巻き込まない。
    /// </summary>
    public static void ReleaseFolderDatabasePools(string dbPath)
    {
        foreach (var mode in new[] { SqliteOpenMode.ReadWrite, SqliteOpenMode.ReadWriteCreate })
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = mode }.ToString());
            SqliteConnection.ClearPool(connection);
        }

        ReleasePool(dbPath);
    }

    /// <summary>ディレクトリ内の DB の接続プールを閉じてから、ディレクトリごと削除する（検索対象フォルダごとの DB を置くディレクトリ用）。</summary>
    public static void DeleteDirectory(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        foreach (var db in Directory.EnumerateFiles(directory, "*.db"))
        {
            ReleaseFolderDatabasePools(db);
        }

        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
            // 後始末に失敗しても、テストの結果には影響させない（一時ディレクトリ）。
        }
    }
}
