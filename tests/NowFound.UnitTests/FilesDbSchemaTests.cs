using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NowFound.Infrastructure.Data;

namespace NowFound.UnitTests;

/// <summary>
/// files.db のスキーマの用意（<see cref="FilesDbSchema"/>）と、検索用の索引のマイグレーション。
/// 既存の files.db へのマイグレーションは件数次第で分単位かかるため、Web は新規のときだけ作り、既存には適用しない。
/// </summary>
public sealed class FilesDbSchemaTests : IAsyncDisposable
{
    private const string BeforeSearchIndexes = "20261014191800_AddDirectoriesUpdateTrigger";

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"nowfound-filesschema-{Guid.NewGuid():N}.db");

    public ValueTask DisposeAsync()
    {
        SqliteTestCleanup.DeleteDatabase(_dbPath);
        return ValueTask.CompletedTask;
    }

    private FilesDbContext NewContext() => new(new DbContextOptionsBuilder<FilesDbContext>()
        .UseSqlite($"Data Source={_dbPath}")
        .AddInterceptors(new SqlitePragmaInterceptor())
        .Options);

    private static async Task<List<string>> FilesIndexesAsync(FilesDbContext db) =>
        await db.Database
            .SqlQuery<string>($"SELECT name AS Value FROM sqlite_master WHERE type = 'index' AND tbl_name = 'Files'")
            .ToListAsync(TestContext.Current.CancellationToken);

    [Fact]
    public async Task CreateIfNew_NewDatabase_AppliesAllMigrations()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = NewContext();

        Assert.True(await FilesDbSchema.CreateIfNewAsync(db, ct));

        Assert.Empty(await db.Database.GetPendingMigrationsAsync(ct));
        var indexes = await FilesIndexesAsync(db);
        Assert.Contains("IX_Files_CreatedAt", indexes);
        Assert.Contains("IX_Files_Size", indexes);
    }

    [Fact]
    public async Task CreateIfNew_ExistingDatabase_LeavesPendingMigrationsForIndexer()
    {
        var ct = TestContext.Current.CancellationToken;
        await using (var old = NewContext())
        {
            await old.GetService<IMigrator>().MigrateAsync(BeforeSearchIndexes, cancellationToken: ct);
        }

        await using var db = NewContext();
        Assert.False(await FilesDbSchema.CreateIfNewAsync(db, ct));

        Assert.Contains(await db.Database.GetPendingMigrationsAsync(ct), m => m.EndsWith("_AddCreatedAtAndSizeIndexes", StringComparison.Ordinal));
        Assert.DoesNotContain("IX_Files_Size", await FilesIndexesAsync(db));

        // Indexer の差分実行は通常のマイグレーションで適用する。
        await db.Database.MigrateAsync(ct);
        var indexes = await FilesIndexesAsync(db);
        Assert.Contains("IX_Files_CreatedAt", indexes);
        Assert.Contains("IX_Files_Size", indexes);
    }

    [Fact]
    public async Task SearchIndexesMigration_CanBeRolledBack()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = NewContext();
        await db.Database.MigrateAsync(ct);

        await db.GetService<IMigrator>().MigrateAsync(BeforeSearchIndexes, cancellationToken: ct);

        var indexes = await FilesIndexesAsync(db);
        Assert.DoesNotContain("IX_Files_CreatedAt", indexes);
        Assert.DoesNotContain("IX_Files_Size", indexes);
        Assert.Contains("IX_Files_ModifiedAt", indexes);
    }
}
