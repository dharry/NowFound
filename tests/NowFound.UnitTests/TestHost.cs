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
        services.AddInfrastructure($"Data Source={_dbPath}", _filesDir, $"Data Source={_opeDbPath}", passwordHashIterations: 1000);
        Services = services.BuildServiceProvider();
    }

    // マイグレーションと初期データ投入は毎回同じ結果になるので、プロセスで 1 回だけ行い、各テストはそのファイルをコピーして使う。
    private static readonly Lazy<Task<(string Main, string Ope)>> SeededTemplate = new(() => Task.Run(() => BuildTemplateAsync(seed: true)));
    private static readonly Lazy<Task<(string Main, string Ope)>> EmptyTemplate = new(() => Task.Run(() => BuildTemplateAsync(seed: false)));

    public static async Task<TestHost> CreateAsync(bool seed = true)
    {
        var (main, ope) = await (seed ? SeededTemplate : EmptyTemplate).Value;
        var host = new TestHost();
        File.Copy(main, host._dbPath);
        File.Copy(ope, host._opeDbPath);
        return host;
    }

    /// <summary>マイグレーション済み（<paramref name="seed"/> なら初期データ投入済み）の DB を作り、そのファイルの場所を返す。ファイルはプロセス終了時に消す。</summary>
    private static async Task<(string Main, string Ope)> BuildTemplateAsync(bool seed)
    {
        var host = new TestHost();
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
            await scope.ServiceProvider.GetRequiredService<OperationLogDbContext>().Database.MigrateAsync();
            if (seed)
            {
                await DataSeeder.SeedAsync(
                    scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>(),
                    scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>(),
                    scope.ServiceProvider.GetRequiredService<AppDbContext>());
                await DataSeeder.SeedDefaultGroupAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>());
            }
        }

        // 接続を閉じて WAL をメインのファイルへ書き戻してから、コピー元にする。
        await host.Services.DisposeAsync();
        SqliteTestCleanup.ReleasePool(host._dbPath);
        SqliteTestCleanup.ReleasePool(host._opeDbPath);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            SqliteTestCleanup.DeleteDatabase(host._dbPath);
            SqliteTestCleanup.DeleteDatabase(host._opeDbPath);
        };
        return (host._dbPath, host._opeDbPath);
    }

    public async ValueTask DisposeAsync()
    {
        await Services.DisposeAsync();
        SqliteTestCleanup.DeleteDatabase(_dbPath);
        SqliteTestCleanup.DeleteDirectory(_filesDir);
        SqliteTestCleanup.DeleteDatabase(_opeDbPath);
    }
}
