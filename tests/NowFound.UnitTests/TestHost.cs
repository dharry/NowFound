using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NowFound.Infrastructure;
using NowFound.Infrastructure.Data;
using NowFound.Infrastructure.Identity;

namespace NowFound.UnitTests;

/// <summary>一時ファイルの SQLite を使ったインフラ層のテストホスト。</summary>
public sealed class TestHost : IAsyncDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"nowfound-test-{Guid.NewGuid():N}.db");
    private readonly string _opeDbPath = Path.Combine(Path.GetTempPath(), $"nowfound-testope-{Guid.NewGuid():N}.db");
    private readonly string _filesDir = Path.Combine(Path.GetTempPath(), $"nowfound-testfiles-{Guid.NewGuid():N}");

    public ServiceProvider Services { get; }

    /// <summary>検索対象フォルダごとの DB（folder-{Id}.db）を置くディレクトリ。</summary>
    public string FilesDirectory => _filesDir;

    /// <summary>検索対象フォルダごとの DB を開くファクトリ（DI に登録されたもの）。</summary>
    public IFilesDbFactory FilesFactory => Services.GetRequiredService<IFilesDbFactory>();

    /// <summary>同じディレクトリの DB を開くファクトリを、独自のインターセプターなどを付けて作る（実行した SQL を記録するときなど）。</summary>
    public IFilesDbFactory CreateFilesFactory(Action<DbContextOptionsBuilder<FilesDbContext>> configure) =>
        new FilesDbFactory(_filesDir, 0, configure);

    /// <summary>テスト用のエントリを、検索対象フォルダごとの DB に直接投入する。</summary>
    internal FilesSeeder CreateSeeder() => new(FilesFactory);

    private TestHost()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInfrastructure($"Data Source={_dbPath}", _filesDir, $"Data Source={_opeDbPath}");
        Services = services.BuildServiceProvider();
    }

    public static async Task<TestHost> CreateAsync(bool seed = true)
    {
        var host = new TestHost();
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
        await scope.ServiceProvider.GetRequiredService<OperationLogDbContext>().Database.MigrateAsync();
        if (seed)
        {
            await DataSeeder.SeedAsync(
                scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>(),
                scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>());
            await DataSeeder.SeedDefaultGroupAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>());
        }

        return host;
    }

    public async ValueTask DisposeAsync()
    {
        await Services.DisposeAsync();
        SqliteTestCleanup.DeleteDatabase(_dbPath);
        SqliteTestCleanup.DeleteDirectory(_filesDir);
        SqliteTestCleanup.DeleteDatabase(_opeDbPath);
    }
}
