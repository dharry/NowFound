using Microsoft.EntityFrameworkCore;
using NowFound.Application.Indexing;
using NowFound.Infrastructure.Data;
using NowFound.Infrastructure.Indexing;

namespace NowFound.UnitTests;

public sealed class FilesDbMaintenanceTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"nowfound-mnt-{Guid.NewGuid():N}");
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"nowfound-mnt-{Guid.NewGuid():N}.db");
    private FilesDbContext _db = null!;

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _db = new FilesDbContext(new DbContextOptionsBuilder<FilesDbContext>()
            .UseSqlite($"Data Source={_dbPath}")
            .AddInterceptors(new SqlitePragmaInterceptor())
            .Options);
        await _db.Database.MigrateAsync();

        for (var d = 0; d < 3; d++)
        {
            for (var f = 0; f < 5; f++)
            {
                var path = Path.Combine(_root, $"dir{d}", $"file{f}.txt");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, "x");
            }
        }

        await new IndexSynchronizer(new FileScanner()).SyncAsync(_db, new IndexTarget(1, _root, true, []));
    }

    public async ValueTask DisposeAsync()
    {
        await _db.DisposeAsync();
        Directory.Delete(_root, recursive: true);
        SqliteTestCleanup.DeleteDatabase(_dbPath);
    }

    [Fact]
    public async Task Run_CreatesStatisticsForFilesIndexes()
    {
        var ct = TestContext.Current.CancellationToken;
        await FilesDbMaintenance.RunAsync(_db, ct);

        var analyzedIndexes = await _db.Database
            .SqlQueryRaw<string>("SELECT idx AS Value FROM sqlite_stat1 WHERE tbl = 'Files' AND idx IS NOT NULL")
            .ToListAsync(ct);
        Assert.Contains("IX_Files_DirectoryId_Name", analyzedIndexes);
        Assert.Contains("IX_Files_Extension", analyzedIndexes);
    }

    [Fact]
    public async Task Run_TruncatesWalFile()
    {
        var ct = TestContext.Current.CancellationToken;
        var wal = new FileInfo(_dbPath + "-wal");
        Assert.True(wal.Exists && wal.Length > 0, "収集後は WAL に書き込みが残っている前提");

        var result = await FilesDbMaintenance.RunAsync(_db, ct);

        Assert.True(result.CheckpointCompleted);
        wal.Refresh();
        Assert.True(!wal.Exists || wal.Length == 0);
    }

    [Fact]
    public async Task Run_KeepsDataAndContextUsable()
    {
        var ct = TestContext.Current.CancellationToken;
        var before = await _db.Files.CountAsync(ct);

        await FilesDbMaintenance.RunAsync(_db, ct);
        await FilesDbMaintenance.RunAsync(_db, ct);

        Assert.Equal(before, await _db.Files.CountAsync(ct));
        Assert.Null(_db.Database.CurrentTransaction);
    }
}
