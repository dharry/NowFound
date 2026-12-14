using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace NowFound.Infrastructure.Data;

/// <summary>
/// 検索対象フォルダごとの DB（folder-{Id}.db）を開く。
/// DB は検索対象フォルダごとに分けるため、フォルダの Id から DB を選ぶ。Web は読み取り、Indexer は書き込みに使う。
/// </summary>
public interface IFilesDbFactory
{
    /// <summary>DB を置くディレクトリ。</summary>
    string Directory { get; }

    /// <summary>フォルダの DB のパス（folder-{Id}.db）。DB があるかは問わない。</summary>
    string PathFor(int searchFolderId);

    /// <summary>DB があるか（まだ収集されていなければ false）。</summary>
    bool Exists(int searchFolderId);

    /// <summary>DB のあるフォルダの Id（DB ファイルの名前から求める）。</summary>
    IReadOnlyList<int> ExistingFolderIds();

    /// <summary>読み取り用に開く（Web）。DB を作らず、なければ null。呼び出し側が破棄する。</summary>
    FilesDbContext? OpenForRead(int searchFolderId);

    /// <summary>書き込み用に開く（Indexer）。ディレクトリ・DB がなければ作り、未適用のマイグレーションを適用する。呼び出し側が破棄する。</summary>
    Task<FilesDbContext> OpenForWriteAsync(int searchFolderId, CancellationToken ct = default);

    /// <summary>DB のファイル（WAL などを含む）を削除する。開いている接続があれば先に閉じる。</summary>
    void Delete(int searchFolderId);
}

/// <param name="directory">DB を置くディレクトリ。</param>
/// <param name="mmapSizeBytes">DB の接続に設定する mmap_size（バイト）。0 で無効。</param>
/// <param name="configure">コンテキストのオプションを追加で設定する（テストでコマンドを記録するインターセプターを付けるときなど）。</param>
public sealed class FilesDbFactory(
    string directory, long mmapSizeBytes = 0, Action<DbContextOptionsBuilder<FilesDbContext>>? configure = null) : IFilesDbFactory
{
    private const string Prefix = "folder-";
    private const string Extension = ".db";

    private readonly SqlitePragmaInterceptor _interceptor = new(mmapSizeBytes);

    public string Directory { get; } = Path.GetFullPath(directory);

    public string PathFor(int searchFolderId) => Path.Combine(Directory, $"{Prefix}{searchFolderId}{Extension}");

    public bool Exists(int searchFolderId) => File.Exists(PathFor(searchFolderId));

    public IReadOnlyList<int> ExistingFolderIds()
    {
        if (!System.IO.Directory.Exists(Directory))
        {
            return [];
        }

        // folder-{Id}.db だけ。folder-1.db.rebuild や -wal、ロックファイルは拡張子が .db ではないため含まれない。
        return [.. System.IO.Directory.EnumerateFiles(Directory, $"{Prefix}*{Extension}")
            .Select(path => Path.GetFileNameWithoutExtension(path)[Prefix.Length..])
            .Select(text => int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) ? id : (int?)null)
            .OfType<int>()
            .Order()];
    }

    public FilesDbContext? OpenForRead(int searchFolderId) =>
        Exists(searchFolderId) ? Create(searchFolderId, SqliteOpenMode.ReadWrite) : null;

    public async Task<FilesDbContext> OpenForWriteAsync(int searchFolderId, CancellationToken ct = default)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var db = Create(searchFolderId, SqliteOpenMode.ReadWriteCreate);
        try
        {
            await db.Database.MigrateAsync(ct);
            return db;
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    public void Delete(int searchFolderId)
    {
        var path = PathFor(searchFolderId);
        if (!System.IO.Directory.Exists(Directory))
        {
            return;
        }

        // 接続プールに残った接続がファイルを開いたままにしないよう、先に閉じる（開き方ごとに別のプールになる）。
        foreach (var mode in new[] { SqliteOpenMode.ReadWrite, SqliteOpenMode.ReadWriteCreate })
        {
            using var connection = new SqliteConnection(ConnectionString(searchFolderId, mode));
            SqliteConnection.ClearPool(connection);
        }

        foreach (var suffix in new[] { string.Empty, "-journal", "-wal", "-shm", ".rebuild", ".rebuild-journal", ".rebuild-wal", ".rebuild-shm" })
        {
            File.Delete(path + suffix);
        }
    }

    private FilesDbContext Create(int searchFolderId, SqliteOpenMode mode)
    {
        var builder = new DbContextOptionsBuilder<FilesDbContext>()
            .UseSqlite(ConnectionString(searchFolderId, mode))
            .AddInterceptors(_interceptor);
        configure?.Invoke(builder);
        return new FilesDbContext(builder.Options);
    }

    private string ConnectionString(int searchFolderId, SqliteOpenMode mode) =>
        new SqliteConnectionStringBuilder { DataSource = PathFor(searchFolderId), Mode = mode }.ToString();
}
