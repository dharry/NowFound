using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using NowFound.Application.Indexing;
using NowFound.Infrastructure.Data;

namespace NowFound.Infrastructure.Indexing;

/// <summary>files.db に保存済みのエントリ 1 件（フォルダ単位の突き合わせ用）。</summary>
public sealed record StoredFile(
    long Id, string Name, bool IsDirectory, long? Size, int? OwnerId, DateTime ModifiedAt, DateTime CreatedAt);

/// <summary>
/// 走査中の files.db への書き込みをまとめて行うセッション。
/// プリペアド SQL を使い回し、1 つのトランザクションで書き続けて <c>commitInterval</c> 件ごとにコミットする。
/// 新しいフォルダ 1 件ごとのコミットや、フォルダごとの EF Core クエリ（数十万回）による負荷をなくすため。
/// </summary>
/// <remarks>
/// files.db に書き込むのは Indexer だけで、Web はコミット済みの内容を読む（WAL）ため、長めのトランザクションでも検索は妨げない。
/// 完了（<see cref="CompleteAsync"/>）せずに破棄した場合、最後のコミット以降の書き込みは取り消される。
/// </remarks>
public sealed class FilesWriteSession : IAsyncDisposable
{
    /// <summary>EF Core（SQLite）が DateTime を TEXT に保存するときと同じ書式。</summary>
    private const string DateTimeFormat = "yyyy-MM-dd HH:mm:ss.FFFFFFF";

    private readonly FilesDbContext _db;
    private readonly int _commitInterval;
    private readonly SqliteCommand[] _commands;
    private readonly SqliteCommand _insertDirectory;
    private readonly SqliteCommand _insertOwner;
    private readonly SqliteCommand _selectFolderFiles;
    private readonly SqliteCommand _insertFile;
    private readonly SqliteCommand _updateFile;
    private readonly SqliteCommand _deleteFile;
    private IDbContextTransaction? _transaction;
    private int _pendingWrites;

    private FilesWriteSession(FilesDbContext db, IDbContextTransaction transaction, int commitInterval)
    {
        _db = db;
        _transaction = transaction;
        _commitInterval = Math.Max(1, commitInterval);
        var connection = (SqliteConnection)db.Database.GetDbConnection();

        _insertDirectory = Create(connection, "INSERT INTO Directories (SearchFolderId, Path) VALUES ($folderId, $path) RETURNING Id;",
            ("$folderId", SqliteType.Integer), ("$path", SqliteType.Text));
        _insertOwner = Create(connection, "INSERT INTO Owners (Name) VALUES ($name) RETURNING Id;",
            ("$name", SqliteType.Text));
        _selectFolderFiles = Create(connection, """
            SELECT Id, Name, IsDirectory, Size, OwnerId, ModifiedAt, CreatedAt FROM Files WHERE DirectoryId = $dirId;
            """,
            ("$dirId", SqliteType.Integer));
        _insertFile = Create(connection, """
            INSERT INTO Files (SearchFolderId, DirectoryId, Name, IsDirectory, Size, Extension, OwnerId, ModifiedAt, CreatedAt)
            VALUES ($folderId, $dirId, $name, $isDir, $size, $ext, $ownerId, $modAt, $creAt);
            """,
            ("$folderId", SqliteType.Integer), ("$dirId", SqliteType.Integer), ("$name", SqliteType.Text),
            ("$isDir", SqliteType.Integer), ("$size", SqliteType.Integer), ("$ext", SqliteType.Text),
            ("$ownerId", SqliteType.Integer), ("$modAt", SqliteType.Text), ("$creAt", SqliteType.Text));
        _updateFile = Create(connection, """
            UPDATE Files SET IsDirectory = $isDir, Extension = $ext, Size = $size, OwnerId = $ownerId,
                ModifiedAt = $modAt, CreatedAt = $creAt
            WHERE Id = $id;
            """,
            ("$id", SqliteType.Integer), ("$isDir", SqliteType.Integer), ("$ext", SqliteType.Text), ("$size", SqliteType.Integer),
            ("$ownerId", SqliteType.Integer), ("$modAt", SqliteType.Text), ("$creAt", SqliteType.Text));
        _deleteFile = Create(connection, "DELETE FROM Files WHERE Id = $id;", ("$id", SqliteType.Integer));

        _commands = [_insertDirectory, _insertOwner, _selectFolderFiles, _insertFile, _updateFile, _deleteFile];
        AttachTransaction();
        foreach (var command in _commands)
        {
            command.Prepare();
        }
    }

    /// <summary>コミットした回数（最後の <see cref="CompleteAsync"/> を含む）。</summary>
    public int CommitCount { get; private set; }

    /// <param name="commitInterval">この件数の書き込みごとにコミットする。</param>
    public static async Task<FilesWriteSession> BeginAsync(FilesDbContext db, int commitInterval, CancellationToken ct = default)
    {
        // EF Core の接続を開いたままにし、同じ接続・トランザクションでプリペアド SQL を実行する。
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            var transaction = await db.Database.BeginTransactionAsync(ct);
            return new FilesWriteSession(db, transaction, commitInterval);
        }
        catch
        {
            await db.Database.CloseConnectionAsync();
            throw;
        }
    }

    public async Task<int> InsertDirectoryAsync(int searchFolderId, string path, CancellationToken ct = default)
    {
        _insertDirectory.Parameters["$folderId"].Value = searchFolderId;
        _insertDirectory.Parameters["$path"].Value = path;
        var id = Convert.ToInt32(await _insertDirectory.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        await CountWriteAsync(ct);
        return id;
    }

    public async Task<int> InsertOwnerAsync(string name, CancellationToken ct = default)
    {
        _insertOwner.Parameters["$name"].Value = name;
        var id = Convert.ToInt32(await _insertOwner.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        await CountWriteAsync(ct);
        return id;
    }

    /// <summary>フォルダ直下に保存済みのエントリ。</summary>
    public async Task<List<StoredFile>> LoadFolderFilesAsync(int directoryId, CancellationToken ct = default)
    {
        _selectFolderFiles.Parameters["$dirId"].Value = directoryId;
        var files = new List<StoredFile>();
        await using var reader = await _selectFolderFiles.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            files.Add(new StoredFile(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetBoolean(2),
                reader.IsDBNull(3) ? null : reader.GetInt64(3),
                reader.IsDBNull(4) ? null : reader.GetInt32(4),
                reader.GetDateTime(5),
                reader.GetDateTime(6)));
        }

        return files;
    }

    public async Task InsertFileAsync(int searchFolderId, int directoryId, ScannedEntry entry, int? ownerId, CancellationToken ct = default)
    {
        var p = _insertFile.Parameters;
        p["$folderId"].Value = searchFolderId;
        p["$dirId"].Value = directoryId;
        p["$name"].Value = entry.Name;
        SetAttributes(p, entry, ownerId);
        await _insertFile.ExecuteNonQueryAsync(ct);
        await CountWriteAsync(ct);
    }

    public async Task UpdateFileAsync(long id, ScannedEntry entry, int? ownerId, CancellationToken ct = default)
    {
        var p = _updateFile.Parameters;
        p["$id"].Value = id;
        SetAttributes(p, entry, ownerId);
        await _updateFile.ExecuteNonQueryAsync(ct);
        await CountWriteAsync(ct);
    }

    public async Task DeleteFileAsync(long id, CancellationToken ct = default)
    {
        _deleteFile.Parameters["$id"].Value = id;
        await _deleteFile.ExecuteNonQueryAsync(ct);
        await CountWriteAsync(ct);
    }

    /// <summary>残りをコミットしてトランザクションを終える。以降は書き込めない（接続は破棄まで開いたまま）。</summary>
    public async Task CompleteAsync(CancellationToken ct = default)
    {
        var transaction = _transaction ?? throw new InvalidOperationException("The write session has already been completed.");
        await transaction.CommitAsync(ct);
        await transaction.DisposeAsync();
        _transaction = null;
        CommitCount++;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var command in _commands)
        {
            await command.DisposeAsync();
        }

        if (_transaction is not null)
        {
            // 完了していない（例外・中断）場合は、最後のコミット以降を取り消す。
            await _transaction.DisposeAsync();
            _transaction = null;
        }

        await _db.Database.CloseConnectionAsync();
    }

    private async Task CountWriteAsync(CancellationToken ct)
    {
        if (++_pendingWrites < _commitInterval)
        {
            return;
        }

        var transaction = _transaction ?? throw new InvalidOperationException("The write session has already been completed.");
        await transaction.CommitAsync(ct);
        await transaction.DisposeAsync();
        CommitCount++;
        _transaction = await _db.Database.BeginTransactionAsync(ct);
        AttachTransaction();
        _pendingWrites = 0;
    }

    private void AttachTransaction()
    {
        var transaction = (SqliteTransaction)_transaction!.GetDbTransaction();
        foreach (var command in _commands)
        {
            command.Transaction = transaction;
        }
    }

    private static void SetAttributes(SqliteParameterCollection p, ScannedEntry entry, int? ownerId)
    {
        p["$isDir"].Value = entry.IsDirectory ? 1 : 0;
        p["$size"].Value = (object?)entry.Size ?? DBNull.Value;
        p["$ext"].Value = entry.Extension;
        p["$ownerId"].Value = (object?)ownerId ?? DBNull.Value;
        p["$modAt"].Value = entry.ModifiedAt.ToString(DateTimeFormat, CultureInfo.InvariantCulture);
        p["$creAt"].Value = entry.CreatedAt.ToString(DateTimeFormat, CultureInfo.InvariantCulture);
    }

    private static SqliteCommand Create(SqliteConnection connection, string sql, params (string Name, SqliteType Type)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, type) in parameters)
        {
            command.Parameters.Add(name, type);
        }

        return command;
    }
}
