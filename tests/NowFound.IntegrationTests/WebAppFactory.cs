using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using NowFound.Infrastructure.Data;

namespace NowFound.IntegrationTests;

/// <param name="buildTemplate">マイグレーション済み・シード済みの DB を作る「テンプレート用」のとき true（DB は破棄時も消さない）。</param>
public sealed class WebAppFactory(string? pathBase = null, int? loginRateLimit = 100, bool buildTemplate = false) : WebApplicationFactory<Program>
{
    // マイグレーションと初期データ投入はテストごとに同じ結果になるので、プロセスで 1 回だけ行い、各テストはそのファイルをコピーして使う。
    private static readonly Lazy<(string Main, string Ope)> Template = new(CreateTemplate);

    private bool _templateApplied;

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"nowfound-it-{Guid.NewGuid():N}.db");

    private readonly string _opeDbPath = Path.Combine(Path.GetTempPath(), $"nowfound-it-ope-{Guid.NewGuid():N}.db");

    /// <summary>検索対象フォルダごとの DB（folder-{Id}.db）を置くディレクトリ。</summary>
    private readonly string _filesDir = Path.Combine(Path.GetTempPath(), $"nowfound-it-files-{Guid.NewGuid():N}");

    private static (string Main, string Ope) CreateTemplate()
    {
        using (var factory = new WebAppFactory(buildTemplate: true))
        {
            _ = factory.Services; // ホストを起動して、マイグレーションと初期データ投入を済ませる。
            var paths = (factory._dbPath, factory._opeDbPath);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => DeleteDbFiles(paths.Item1, paths.Item2);
            return paths;
        }
    }

    private static void DeleteDbFiles(params string[] paths)
    {
        foreach (var path in paths)
        {
            foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
            {
                try
                {
                    File.Delete(path + suffix);
                }
                catch (IOException)
                {
                }
            }
        }
    }

    private static void ClearPool(string path)
    {
        using var connection = new SqliteConnection($"Data Source={path}");
        SqliteConnection.ClearPool(connection);
    }

    /// <summary>テンプレートの DB を、このファクトリの DB の場所へコピーする（ホストが起動する前に 1 回だけ）。</summary>
    private void ApplyTemplate()
    {
        if (_templateApplied || buildTemplate)
        {
            return;
        }

        _templateApplied = true;
        var template = Template.Value;
        File.Copy(template.Main, _dbPath, overwrite: true);
        File.Copy(template.Ope, _opeDbPath, overwrite: true);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ApplyTemplate();
        builder.UseEnvironment("Development");
        if (pathBase is not null)
        {
            builder.UseSetting("PathBase", pathBase);
        }
        if (loginRateLimit is not null)
        {
            builder.UseSetting("RateLimiting:Login:PermitLimit", loginRateLimit.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        // パスワードのハッシュ計算（PBKDF2）をテストでは軽くする（Development のときだけ有効）。
        builder.UseSetting("Security:PasswordHashIterations", "1000");
        builder.UseSetting("Logging:File:Enabled", "false");
        builder.UseSetting("ConnectionStrings:MainDb", $"Data Source={_dbPath}");
        builder.UseSetting("Database:FilesDirectory", _filesDir);
        builder.UseSetting("ConnectionStrings:OperationLogDb", $"Data Source={_opeDbPath}");
    }

    /// <summary>検索対象フォルダの DB（folder-{Id}.db）を、テスト用のエントリを投入するために書き込み用に開く（なければ作る）。呼び出し側が破棄する。</summary>
    public Task<FilesDbContext> OpenFolderDbAsync(int searchFolderId) =>
        Services.GetRequiredService<IFilesDbFactory>().OpenForWriteAsync(searchFolderId);

    public HttpClient CreateBrowserLikeClient() => CreateClient(new WebApplicationFactoryClientOptions
    {
        AllowAutoRedirect = false,
        HandleCookies = true,
    });

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        // 並列で動く他のテストの接続を巻き込まないよう、このファクトリの DB のプールだけを閉じる。
        ClearPool(_dbPath);
        ClearPool(_opeDbPath);
        if (buildTemplate)
        {
            return; // テンプレートの DB は、プロセス終了時に消す。
        }

        if (Directory.Exists(_filesDir))
        {
            foreach (var db in Directory.EnumerateFiles(_filesDir, "*.db"))
            {
                // 開き方（読み取り用 / 書き込み用）ごとに別のプールになるので、両方を閉じる。
                foreach (var mode in new[] { SqliteOpenMode.ReadWrite, SqliteOpenMode.ReadWriteCreate })
                {
                    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Mode = mode }.ToString());
                    SqliteConnection.ClearPool(connection);
                }
            }

            try
            {
                Directory.Delete(_filesDir, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
        {
            try
            {
                File.Delete(_dbPath + suffix);
                File.Delete(_opeDbPath + suffix);
            }
            catch (IOException)
            {
            }
        }
    }
}
