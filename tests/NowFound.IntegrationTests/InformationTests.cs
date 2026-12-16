using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NowFound.Domain.Entities;
using NowFound.Infrastructure.Data;
using NowFound.Web;

namespace NowFound.IntegrationTests;

public sealed class InformationTests : IDisposable
{
    private readonly WebAppFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Admin_SeesHostRuntimeAndDatabaseInformation_AndNavLink()
    {
        var admin = _factory.CreateBrowserLikeClient();
        await admin.LoginAsAdminAsync();
        await AddFolderAsync(admin, "Docs");

        var response = await admin.GetAsync("/Information", TestContext.Current.CancellationToken);
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(Environment.MachineName, html);
        Assert.Contains(System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription, html);
        Assert.Contains("main.db", html);
        Assert.Contains("ope.db", html);

        // ファイル情報の DB は検索対象フォルダごと。まだ収集されていないフォルダは、その旨を出す。
        Assert.Contains("ファイル情報: Docs", html);
        Assert.Contains("folder-1.db", html);
        Assert.Contains("未収集", html);
        Assert.Contains("SQLite", html);
        Assert.Contains("href=\"/Information\"", html);
    }

    private static Task<HttpResponseMessage> AddFolderAsync(HttpClient admin, string name) =>
        admin.PostFormAsync("/Folders/Save", "/Folders/Create",
            [new("Name", name), new("Path", Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar))]);

    [Fact]
    public async Task Admin_FilesDbCounts_ComeFromIndexerStatistics_WithNote()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = _factory.CreateBrowserLikeClient();
        await admin.LoginAsAdminAsync();
        await AddFolderAsync(admin, "Docs");
        const string Note = "最終収集時点の件数";

        // Indexer の実行前（DB がない）は件数を出さず、注記も出さない。
        var before = await admin.GetStringAsync("/Information", ct);
        Assert.DoesNotContain("<li>Files:", before);
        Assert.DoesNotContain(Note, before);

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            await using var files = await _factory.OpenFolderDbAsync(1);
            var directory = new DirectoryEntry { Path = Path.GetTempPath() };
            files.Directories.Add(directory);
            await files.SaveChangesAsync(ct);
            var now = DateTime.UtcNow;
            files.Files.AddRange(new[] { "a.dat", "b.dat" }.Select(name => new FileEntry
            {
                DirectoryId = directory.Id, Name = name, Extension = "dat", Size = 1, ModifiedAt = now, CreatedAt = now,
            }));
            await files.SaveChangesAsync(ct);
            await files.Database.ExecuteSqlRawAsync("PRAGMA analysis_limit=1000; ANALYZE;", ct);
        }

        var after = await admin.GetStringAsync("/Information", ct);

        Assert.Contains("ファイル情報: Docs", after);
        Assert.Contains("<li>Files: 2 *</li>", after);
        Assert.Contains("<li>Directories: 1 *</li>", after);
        Assert.Contains(Note, after);
        Assert.DoesNotContain("<li>AspNetUsers: 1 *</li>", after);
    }

    [Fact]
    public async Task Anonymous_IsRedirectedToLogin()
    {
        var client = _factory.CreateBrowserLikeClient();

        var response = await client.GetAsync("/Information", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("/Account/Login", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task NonAdmin_SeesOnlyComputerNameAndDotNet()
    {
        var admin = _factory.CreateBrowserLikeClient();
        await admin.LoginAsAdminAsync();
        await admin.PostFormAsync("/Users/Create", "/Users/Create",
            [new("Email", "user@example.com"), new("Password", "Passw0rd!"), new("RequirePasswordChange", "false")]);

        var user = _factory.CreateBrowserLikeClient();
        await user.LoginAsync("user@example.com", "Passw0rd!");

        var response = await user.GetAsync("/Information", TestContext.Current.CancellationToken);
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("href=\"/Information\"", html);
        Assert.Contains(Environment.MachineName, html);
        Assert.Contains(System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription, html);
        Assert.DoesNotContain(System.Runtime.InteropServices.RuntimeInformation.OSDescription, html);
        Assert.DoesNotContain("main.db", html);
        Assert.DoesNotContain("files.db", html);
        Assert.Contains(Environment.Version.ToString(), html);
        Assert.DoesNotContain($"({System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture})", html);
        Assert.Contains("製品バージョン", html);
        Assert.Contains(ProductInfo.Version, html);
    }

    [Fact]
    public void ProductVersion_MatchesRepositoryVersionFile()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "VERSION")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        var expected = File.ReadAllText(Path.Combine(dir.FullName, "VERSION")).Trim();
        Assert.Equal(expected, ProductInfo.Version);
        Assert.Matches(@"^\d+\.\d+\.\d+", ProductInfo.Version);
    }

    [Fact]
    public async Task Footer_ShowsVersionAndMachineName_ForSignedInUsersOnly()
    {
        var anonymous = _factory.CreateBrowserLikeClient();
        var login = await anonymous.GetStringAsync("/Account/Login", TestContext.Current.CancellationToken);
        Assert.DoesNotContain("Powered by NowFound", login);

        var admin = _factory.CreateBrowserLikeClient();
        await admin.LoginAsAdminAsync();
        var home = await admin.GetStringAsync("/", TestContext.Current.CancellationToken);

        Assert.Contains($"Powered by NowFound v{ProductInfo.Version}（稼働ホスト: {Environment.MachineName}）", home);
        Assert.DoesNotContain("ファイル情報の更新", home);
        Assert.DoesNotContain(ProductInfo.Author, home);

        // 製作者とファイル情報の最終更新は「情報」画面の製品欄に出す。
        var information = await admin.GetStringAsync("/Information", TestContext.Current.CancellationToken);
        Assert.Contains(ProductInfo.Author, information);
        Assert.Contains("ファイル情報の最終更新", information);
    }
}
