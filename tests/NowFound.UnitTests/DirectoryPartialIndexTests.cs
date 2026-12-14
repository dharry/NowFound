using Microsoft.EntityFrameworkCore;
using NowFound.Infrastructure.Data;

namespace NowFound.UnitTests;

/// <summary>差分更新の開始時のディレクトリ抽出（<c>Files WHERE IsDirectory</c>）が、部分索引で引かれる。</summary>
public sealed class DirectoryPartialIndexTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"nowfound-dirindex-{Guid.NewGuid():N}.db");
    private FilesDbContext _db = null!;

    public async ValueTask InitializeAsync()
    {
        _db = new FilesDbContext(new DbContextOptionsBuilder<FilesDbContext>()
            .UseSqlite($"Data Source={_dbPath}")
            .AddInterceptors(new SqlitePragmaInterceptor())
            .Options);
        await _db.Database.MigrateAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _db.DisposeAsync();
        SqliteTestCleanup.DeleteDatabase(_dbPath);
    }

    [Fact]
    public async Task DirectoryScanCacheQuery_UsesThePartialIndex()
    {
        var sql = _db.Files.AsNoTracking()
            .Where(f => f.IsDirectory)
            .Select(f => new { f.DirectoryId, f.Name, f.ModifiedAt })
            .ToQueryString();

        var connection = _db.Database.GetDbConnection();
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + sql;
        var plan = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken))
        {
            while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            {
                plan.Add(reader.GetString(3));
            }
        }

        Assert.Contains(plan, p => p.Contains("IX_Files_Directories", StringComparison.Ordinal));
    }
}
