using Microsoft.EntityFrameworkCore;
using NowFound.Domain.Entities;
using NowFound.Infrastructure.Data;

namespace NowFound.UnitTests;

/// <summary>検索対象フォルダごとの DB（folder-{Id}.db）を開くファクトリと、その DB のスキーマ。</summary>
public sealed class FilesDbFactoryTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"nowfound-filesfactory-{Guid.NewGuid():N}");
    private readonly FilesDbFactory _factory;

    public FilesDbFactoryTests() => _factory = new FilesDbFactory(_directory);

    public void Dispose() => SqliteTestCleanup.DeleteDirectory(_directory);

    private static async Task<List<string>> SqlAsync(FilesDbContext db, string sql) =>
        await db.Database.SqlQueryRaw<string>(sql).ToListAsync(TestContext.Current.CancellationToken);

    [Fact]
    public void PathFor_IsFolderIdInTheFilesDirectory()
    {
        Assert.Equal(Path.Combine(Path.GetFullPath(_directory), "folder-7.db"), _factory.PathFor(7));
        Assert.Equal(Path.GetFullPath(_directory), _factory.Directory);
    }

    [Fact]
    public void NotCollectedYet_DoesNotExist_AndOpenForReadReturnsNullWithoutCreatingAnything()
    {
        Assert.False(_factory.Exists(1));
        Assert.Null(_factory.OpenForRead(1));
        Assert.Empty(_factory.ExistingFolderIds());
        Assert.False(Directory.Exists(_directory)); // 読み取り用に開くだけでは、ディレクトリも DB も作らない。
    }

    [Fact]
    public async Task OpenForWrite_CreatesTheDirectoryAndTheDatabase_WithTheLatestSchema()
    {
        await using var db = await _factory.OpenForWriteAsync(3, TestContext.Current.CancellationToken);

        Assert.True(_factory.Exists(3));
        Assert.True(File.Exists(Path.Combine(_directory, "folder-3.db")));
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken));

        var tables = await SqlAsync(db, "SELECT name AS Value FROM sqlite_master WHERE type = 'table'");
        Assert.Contains("Files", tables);
        Assert.Contains("Directories", tables);
        Assert.Contains("Owners", tables);
        Assert.Contains("IndexState", tables);
        Assert.Contains("FilesFts", tables);
        Assert.Contains("DirectoriesFts", tables);
        Assert.DoesNotContain("IndexFolderStates", tables);
    }

    [Fact]
    public async Task Schema_HasNoSearchFolderIdColumn_AndKeepsTheSearchIndexes()
    {
        await using var db = await _factory.OpenForWriteAsync(1, TestContext.Current.CancellationToken);

        // DB は 1 つのフォルダだけを持つので、エントリにフォルダの Id は持たない。
        Assert.DoesNotContain("SearchFolderId", await SqlAsync(db, "SELECT name AS Value FROM pragma_table_info('Files')"));
        Assert.DoesNotContain("SearchFolderId", await SqlAsync(db, "SELECT name AS Value FROM pragma_table_info('Directories')"));
        Assert.Contains("SearchFolderId", await SqlAsync(db, "SELECT name AS Value FROM pragma_table_info('IndexState')"));

        var indexes = await SqlAsync(db, "SELECT name AS Value FROM sqlite_master WHERE type = 'index' AND tbl_name IN ('Files', 'Directories')");
        Assert.DoesNotContain("IX_Files_SearchFolderId", indexes);
        foreach (var expected in new[]
        {
            "IX_Directories_Path", "IX_Files_DirectoryId_Name", "IX_Files_Extension", "IX_Files_ModifiedAt",
            "IX_Files_CreatedAt", "IX_Files_Size", "IX_Files_OwnerId",
        })
        {
            Assert.Contains(expected, indexes);
        }
    }

    [Fact]
    public async Task OpenForWrite_UsesWalMode_AndSearchesTheFileNameWithFts()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await _factory.OpenForWriteAsync(1, ct);
        var directory = new DirectoryEntry { Path = "/data/reports" };
        db.Directories.Add(directory);
        await db.SaveChangesAsync(ct);
        var now = DateTime.UtcNow;
        db.Files.Add(new FileEntry { DirectoryId = directory.Id, Name = "budget-2026.xlsx", Extension = "xlsx", ModifiedAt = now, CreatedAt = now });
        await db.SaveChangesAsync(ct);

        Assert.Equal(["wal"], await SqlAsync(db, "SELECT journal_mode AS Value FROM pragma_journal_mode"));
        Assert.Equal(["budget-2026.xlsx"], await SqlAsync(db, "SELECT f.Name AS Value FROM Files f WHERE f.Id IN (SELECT rowid FROM FilesFts WHERE FilesFts MATCH '\"budget\"')"));
        Assert.Equal(["/data/reports"], await SqlAsync(db, "SELECT d.Path AS Value FROM Directories d WHERE d.Id IN (SELECT rowid FROM DirectoriesFts WHERE DirectoriesFts MATCH '\"reports\"')"));
    }

    [Fact]
    public async Task OpenForRead_ExistingDatabase_ReturnsAContextOnTheSameFile()
    {
        var ct = TestContext.Current.CancellationToken;
        await using (var write = await _factory.OpenForWriteAsync(2, ct))
        {
            write.Owners.Add(new OwnerEntry { Name = "CORP\\alice" });
            await write.SaveChangesAsync(ct);
        }

        using var read = _factory.OpenForRead(2);

        Assert.NotNull(read);
        Assert.Equal(["CORP\\alice"], await read.Owners.AsNoTracking().Select(o => o.Name).ToListAsync(ct));
    }

    [Fact]
    public async Task OpenForWrite_CalledAgain_KeepsTheContents()
    {
        var ct = TestContext.Current.CancellationToken;
        await using (var first = await _factory.OpenForWriteAsync(1, ct))
        {
            first.Owners.Add(new OwnerEntry { Name = "kept" });
            await first.SaveChangesAsync(ct);
        }

        await using var second = await _factory.OpenForWriteAsync(1, ct);

        Assert.Equal(["kept"], await second.Owners.AsNoTracking().Select(o => o.Name).ToListAsync(ct));
    }

    [Fact]
    public async Task ExistingFolderIds_ListsOnlyFolderDatabases_InIdOrder()
    {
        var ct = TestContext.Current.CancellationToken;
        foreach (var id in new[] { 12, 2, 5 })
        {
            await (await _factory.OpenForWriteAsync(id, ct)).DisposeAsync();
        }

        // DB ではないファイルは含めない（作り直し中の DB、ロックファイル、名前が合わないもの）。
        foreach (var name in new[] { "folder-2.db.rebuild", "folder-2.db.indexer.lock", "folder-x.db", "other.db", "folder-9.txt" })
        {
            await File.WriteAllTextAsync(Path.Combine(_directory, name), "x", ct);
        }

        Assert.Equal([2, 5, 12], _factory.ExistingFolderIds());
    }

    [Fact]
    public async Task Delete_RemovesTheDatabaseAndItsSidecarFiles_EvenAfterItWasUsed()
    {
        var ct = TestContext.Current.CancellationToken;
        await using (var db = await _factory.OpenForWriteAsync(4, ct))
        {
            db.Owners.Add(new OwnerEntry { Name = "x" });
            await db.SaveChangesAsync(ct);
        }

        using (var read = _factory.OpenForRead(4))
        {
            Assert.Equal(1, await read!.Owners.CountAsync(ct));
        }

        var path = _factory.PathFor(4);
        await File.WriteAllTextAsync(path + ".rebuild", "x", ct);

        _factory.Delete(4);

        Assert.False(_factory.Exists(4));
        Assert.False(File.Exists(path + ".rebuild"));
        Assert.Empty(Directory.GetFiles(_directory, "folder-4.db*"));

        // 同じ Id で作り直せる。
        await using var again = await _factory.OpenForWriteAsync(4, ct);
        Assert.Equal(0, await again.Owners.CountAsync(ct));
    }

    [Fact]
    public void Delete_WhenThereIsNoDatabase_DoesNothing()
    {
        _factory.Delete(99);

        Assert.False(_factory.Exists(99));
    }

    [Fact]
    public async Task Databases_AreIndependentPerFolder()
    {
        var ct = TestContext.Current.CancellationToken;
        await using (var one = await _factory.OpenForWriteAsync(1, ct))
        await using (var two = await _factory.OpenForWriteAsync(2, ct))
        {
            one.Owners.Add(new OwnerEntry { Name = "one" });
            two.Owners.Add(new OwnerEntry { Name = "two" });
            await one.SaveChangesAsync(ct);
            await two.SaveChangesAsync(ct);
        }

        using var read1 = _factory.OpenForRead(1);
        using var read2 = _factory.OpenForRead(2);

        Assert.Equal(["one"], await read1!.Owners.Select(o => o.Name).ToListAsync(ct));
        Assert.Equal(["two"], await read2!.Owners.Select(o => o.Name).ToListAsync(ct));
    }

    [Fact]
    public async Task Configure_IsAppliedToTheOpenedContext()
    {
        var recorded = new List<string>();
        var factory = new FilesDbFactory(_directory, mmapSizeBytes: 0, configure: builder => builder.LogTo(recorded.Add));
        await using var db = await factory.OpenForWriteAsync(1, TestContext.Current.CancellationToken);

        await db.Owners.CountAsync(TestContext.Current.CancellationToken);

        Assert.NotEmpty(recorded);
    }

    [Fact]
    public async Task MmapSize_IsSetOnTheConnections()
    {
        var ct = TestContext.Current.CancellationToken;
        var factory = new FilesDbFactory(_directory, mmapSizeBytes: 64L * 1024 * 1024);
        await using var db = await factory.OpenForWriteAsync(1, ct);
        await db.Database.OpenConnectionAsync(ct);
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "PRAGMA mmap_size;";

        Assert.Equal(64L * 1024 * 1024, Convert.ToInt64(await command.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture));
    }
}
