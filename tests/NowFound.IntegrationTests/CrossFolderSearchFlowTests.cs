using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using NowFound.Application.Settings;
using NowFound.Domain.Entities;

namespace NowFound.IntegrationTests;

/// <summary>フォルダをまたいだ検索（すべてのフォルダ）の画面。管理者の許可の有無、サイドバー、案内、保存した検索、エクスポート。</summary>
public sealed partial class CrossFolderSearchFlowTests : IDisposable
{
    private readonly WebAppFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private static string Root(string name) => Path.GetFullPath(Path.Combine(Path.GetTempPath(), "mk-crossui-" + name));

    [GeneratedRegex(@"<fieldset class=""searchbar-controls""[^>]*disabled")]
    private static partial Regex DisabledControlsRegex();

    /// <summary>Alpha・Beta（それぞれ report を含むファイルが 1 つ）と、DB のない Gamma を用意する。</summary>
    private async Task<HttpClient> SetUpAsync(bool crossFolder)
    {
        var admin = _factory.CreateBrowserLikeClient();
        await admin.LoginAsAdminAsync();
        foreach (var name in new[] { "Alpha", "Beta", "Gamma" })
        {
            await admin.PostFormAsync("/Folders/Save", "/Folders/Create", [new("Name", name), new("Path", Root(name))]);
        }

        await using var scope = _factory.Services.CreateAsyncScope();
        var settings = scope.ServiceProvider.GetRequiredService<IAdminSettingsService>();
        await settings.SetCrossFolderSearchAsync(crossFolder, TestContext.Current.CancellationToken);
        var folders = await settings.ListFoldersAsync(TestContext.Current.CancellationToken);
        foreach (var name in new[] { "Alpha", "Beta" })
        {
            var id = folders.Single(f => f.Name == name).Id;
            await using var files = await _factory.OpenFolderDbAsync(id);
            var directory = new DirectoryEntry { Path = Root(name) };
            files.Directories.Add(directory);
            await files.SaveChangesAsync(TestContext.Current.CancellationToken);
            var now = DateTime.UtcNow;
            files.Files.Add(new FileEntry
            {
                DirectoryId = directory.Id, Name = $"report-{name}.dat", Extension = "dat", Size = 1, ModifiedAt = now, CreatedAt = now,
            });
            await files.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        return admin;
    }

    private async Task<int> FolderIdAsync(string name)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IAdminSettingsService>()
            .ListFoldersAsync(TestContext.Current.CancellationToken)).Single(f => f.Name == name).Id;
    }

    private Task<string> GetAsync(HttpClient client, string url) => client.GetStringAsync(url, TestContext.Current.CancellationToken);

    private const string AllQuery = "/?Conditions[0].Field=FileName&Conditions[0].Text=report";

    [Fact]
    public async Task WhenOff_NoFolder_DisablesTheSearchBox_AndDoesNotSearchAllFolders()
    {
        var admin = await SetUpAsync(crossFolder: false);

        var html = await GetAsync(admin, AllQuery);

        Assert.Matches(DisabledControlsRegex(), html);
        Assert.DoesNotContain("data-all-folders", html);
        Assert.DoesNotContain("report-Alpha.dat", html);
        Assert.DoesNotContain("report-Beta.dat", html);
    }

    [Fact]
    public async Task WhenOn_InitialView_ShowsTheFolderList_WithAnEnabledSearchBox()
    {
        var admin = await SetUpAsync(crossFolder: true);

        var html = await GetAsync(admin, "/");

        Assert.DoesNotMatch(DisabledControlsRegex(), html);
        Assert.Contains("すべてのフォルダを検索します", html);
        Assert.Contains("folder-overview", html);
        Assert.DoesNotContain("検索するフォルダを選んでください。フォルダを選ぶと検索できます。", html);
    }

    [Fact]
    public async Task WhenOn_NoFolderWithConditions_SearchesAllFolders_AndNamesTheScope()
    {
        var admin = await SetUpAsync(crossFolder: true);

        var html = await GetAsync(admin, AllQuery);

        Assert.Contains("report-Alpha.dat", html);
        Assert.Contains("report-Beta.dat", html);
        Assert.Contains("<strong>すべてのフォルダ</strong>", html);
        Assert.Contains("id=\"not-indexed-folders\"", html);
        Assert.Contains("Gamma", html);
    }

    [Fact]
    public async Task WhenOn_TheAllFoldersLink_CarriesTheConditions_AndIsCurrent()
    {
        var admin = await SetUpAsync(crossFolder: true);

        var html = await GetAsync(admin, AllQuery);

        Assert.Matches(@"<a href=""/\?[^""]*Conditions(%5B|\[)0(%5D|\])\.Text=report[^""]*"" class=""current"" data-all-folders=""true"">すべてのフォルダ</a>", html);
    }

    [Fact]
    public async Task WhenOn_ChoosingAFolder_SearchesOnlyThatFolder_AndOffersToClearTheScopeKeepingConditions()
    {
        var admin = await SetUpAsync(crossFolder: true);
        var alpha = await FolderIdAsync("Alpha");

        var html = await GetAsync(admin, $"{AllQuery}&FolderId={alpha}");

        Assert.Contains("report-Alpha.dat", html);
        Assert.DoesNotContain("report-Beta.dat", html);
        Assert.Matches(@"<a href=""/\?[^""]*Conditions(%5B|\[)0(%5D|\])\.Text=report[^""]*""[^>]*data-all-folders=""true"">解除</a>", html);
    }

    [Fact]
    public async Task WhenOn_ASearchWithoutConditionsDoesNotBrowseEveryFolder()
    {
        var admin = await SetUpAsync(crossFolder: true);

        var html = await GetAsync(admin, "/?Conditions[0].Field=FileName&Conditions[0].Text=");

        Assert.DoesNotContain("report-Alpha.dat", html);
        Assert.Contains("folder-overview", html);
    }

    [Fact]
    public async Task Export_WithoutAFolder_IsRefusedWhenOff_AndMergesEveryFolderWhenOn()
    {
        var admin = await SetUpAsync(crossFolder: false);
        var refused = await admin.GetAsync("/Home/Export?Conditions[0].Field=FileName&Conditions[0].Text=report", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IAdminSettingsService>()
                .SetCrossFolderSearchAsync(true, TestContext.Current.CancellationToken);
        }

        var ok = await admin.GetAsync("/Home/Export?Conditions[0].Field=FileName&Conditions[0].Text=report", TestContext.Current.CancellationToken);
        var csv = new UTF8Encoding(false).GetString(await ok.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));

        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Contains("report-Alpha.dat", csv);
        Assert.Contains("report-Beta.dat", csv);
    }

    [Fact]
    public async Task SavedSearch_WithoutAFolder_IsRefusedWhenOff_AndSavedAndRunWhenOn()
    {
        var admin = await SetUpAsync(crossFolder: false);
        var fields = new List<KeyValuePair<string, string>>
        {
            new("Name", "all-reports"), new("IsPublic", "false"),
            new("Conditions[0].Field", "FileName"), new("Conditions[0].Text", "report"),
        };

        var off = await admin.PostFormAsync("/SavedSearches/Create", "/", fields);
        Assert.DoesNotMatch(@"Saved=\d+", off.Headers.Location?.ToString() ?? string.Empty);

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IAdminSettingsService>()
                .SetCrossFolderSearchAsync(true, TestContext.Current.CancellationToken);
        }

        var on = await admin.PostFormAsync("/SavedSearches/Create", "/", fields);
        var location = on.Headers.Location?.ToString() ?? string.Empty;
        Assert.Matches(@"Saved=\d+", location);

        var page = await GetAsync(admin, location);
        Assert.Contains("report-Alpha.dat", page);
        Assert.Contains("report-Beta.dat", page);
        Assert.Contains("<strong>すべてのフォルダ</strong>", page);
    }

    [Fact]
    public async Task SavedSearch_WithoutAFolderOrConditions_IsRefusedEvenWhenOn()
    {
        var admin = await SetUpAsync(crossFolder: true);

        var response = await admin.PostFormAsync("/SavedSearches/Create", "/", [new("Name", "nothing"), new("IsPublic", "false")]);

        Assert.DoesNotMatch(@"Saved=\d+", response.Headers.Location?.ToString() ?? string.Empty);
    }

    [Fact]
    public async Task SavedSearchEditForm_OffersAllFolders_OnlyWhenOn()
    {
        var admin = await SetUpAsync(crossFolder: true);
        await admin.PostFormAsync("/SavedSearches/Create", "/",
        [
            new("Name", "q"), new("IsPublic", "false"), new("Conditions[0].Field", "FileName"), new("Conditions[0].Text", "report"),
        ]);

        var on = await GetAsync(admin, "/SavedSearches/Edit/1");
        Assert.Contains(">すべてのフォルダ</option>", on);
        Assert.DoesNotMatch(@"<select id=""FolderId""[^>]*required", on);

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IAdminSettingsService>()
                .SetCrossFolderSearchAsync(false, TestContext.Current.CancellationToken);
        }

        var off = await GetAsync(admin, "/SavedSearches/Edit/1");
        Assert.DoesNotContain(">すべてのフォルダ</option>", off);
        Assert.Matches(@"<select id=""FolderId""[^>]*required", off);
    }
}
