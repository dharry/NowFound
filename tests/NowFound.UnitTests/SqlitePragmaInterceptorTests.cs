using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NowFound.Infrastructure.Data;

namespace NowFound.UnitTests;

public class SqlitePragmaInterceptorTests
{
    [Fact]
    public async Task Connection_UsesWalAndBusyTimeout()
    {
        await using var host = await TestHost.CreateAsync(seed: false);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var journal = await db.Database.SqlQueryRaw<string>("PRAGMA journal_mode").ToListAsync(TestContext.Current.CancellationToken);
        var timeout = await db.Database.SqlQueryRaw<int>("PRAGMA busy_timeout").ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal("wal", journal.Single());
        Assert.Equal(5000, timeout.Single());
    }

    private static async Task<long> MmapSizeAsync(DbContext db) =>
        (await db.Database.SqlQueryRaw<long>("PRAGMA mmap_size").ToListAsync(TestContext.Current.CancellationToken)).Single();

    private static async Task<long> MmapSizeWithInterceptorAsync(SqlitePragmaInterceptor interceptor)
    {
        var path = Path.Combine(Path.GetTempPath(), $"nowfound-mmap-{Guid.NewGuid():N}.db");
        try
        {
            await using var db = new FilesDbContext(new DbContextOptionsBuilder<FilesDbContext>()
                .UseSqlite($"Data Source={path}")
                .AddInterceptors(interceptor)
                .Options);
            return await MmapSizeAsync(db);
        }
        finally
        {
            SqliteTestCleanup.DeleteDatabase(path);
        }
    }

    [Fact]
    public async Task MmapSize_IsSetWhenSpecified()
    {
        Assert.Equal(1024 * 1024, await MmapSizeWithInterceptorAsync(new SqlitePragmaInterceptor(1024 * 1024)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task MmapSize_ZeroOrNegative_IsNotSet(long requested)
    {
        var interceptor = new SqlitePragmaInterceptor(requested);

        Assert.Equal(0, interceptor.MmapSizeBytes);
        Assert.Equal(0, await MmapSizeWithInterceptorAsync(interceptor));
    }

    [Fact]
    public async Task AddInfrastructure_UsesMmapOnlyForTheFolderDatabases()
    {
        await using var host = await TestHost.CreateAsync(seed: false);
        using var scope = host.Services.CreateScope();

        await using (var folderDb = await host.FilesFactory.OpenForWriteAsync(1, TestContext.Current.CancellationToken))
        {
            Assert.Equal(NowFound.Infrastructure.DependencyInjection.DefaultFilesDbMmapSizeBytes, await MmapSizeAsync(folderDb));
        }

        Assert.Equal(0, await MmapSizeAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>()));
        Assert.Equal(0, await MmapSizeAsync(scope.ServiceProvider.GetRequiredService<OperationLogDbContext>()));
    }
}
