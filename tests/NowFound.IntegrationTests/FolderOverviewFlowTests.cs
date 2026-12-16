using System.Net;
using Microsoft.Extensions.DependencyInjection;
using NowFound.Domain.Entities;
using NowFound.Infrastructure.Data;

namespace NowFound.IntegrationTests;

/// <summary>条件もフォルダ指定もない初期表示では検索せず、検索対象のフォルダ一覧を出す。</summary>
public sealed class FolderOverviewFlowTests : IDisposable
{
    private const string Marker = "overview-marker.txt";

    private readonly WebAppFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private async Task<HttpClient> AdminWithOneFolderAsync()
    {
        var admin = _factory.CreateBrowserLikeClient();
        await admin.LoginAsAdminAsync();

        var root = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
        await admin.PostFormAsync("/Folders/Save", "/Folders/Create", [new("Name", "Temp"), new("Path", root)]);

        await using var scope = _factory.Services.CreateAsyncScope();
        await using var files = await _factory.OpenFolderDbAsync(1);
        var directory = new DirectoryEntry { Path = root };
        files.Directories.Add(directory);
        await files.SaveChangesAsync(TestContext.Current.CancellationToken);
        var now = DateTime.UtcNow;
        files.Files.Add(new FileEntry
        {
            DirectoryId = directory.Id, Name = Marker, Extension = "txt", Size = 1, ModifiedAt = now, CreatedAt = now,
        });
        await files.SaveChangesAsync(TestContext.Current.CancellationToken);
        return admin;
    }

    private static async Task<string> IncrementalAsync(HttpClient client, string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add(Web.Controllers.HomeController.IncrementalHeader, "1");
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task NoConditionAndNoFolder_ShowsTheFolderList_WithoutSearching()
    {
        var admin = await AdminWithOneFolderAsync();

        var html = await admin.GetStringAsync("/", TestContext.Current.CancellationToken);

        Assert.Contains("class=\"folder-overview\"", html);
        Assert.Contains("</span>Temp</span>", html);
        Assert.Contains("data-folder-id=\"1\"", html);
        Assert.DoesNotContain("class=\"folder-path\"", html);
        Assert.DoesNotContain(Marker, html);
        Assert.DoesNotContain("class=\"results-toolbar\"", html);
        Assert.DoesNotContain("class=\"search-elapsed\"", html);
    }

    [Fact]
    public async Task SelectingAFolder_SearchesIt_AndHidesTheFolderList()
    {
        var admin = await AdminWithOneFolderAsync();

        var html = await admin.GetStringAsync("/?FolderId=1", TestContext.Current.CancellationToken);

        Assert.DoesNotContain("class=\"folder-overview\"", html);
        Assert.Contains(Marker, html);
        Assert.Contains("class=\"search-elapsed\"", html);
    }

    [Fact]
    public async Task EnteringAKeyword_Searches_AndHidesTheFolderList()
    {
        var admin = await AdminWithOneFolderAsync();

        var html = await admin.GetStringAsync("/?FolderId=1&Conditions[0].Field=FileName&Conditions[0].Text=overview-marker", TestContext.Current.CancellationToken);

        Assert.DoesNotContain("class=\"folder-overview\"", html);
        Assert.Contains(Marker, html);
    }

    [Fact]
    public async Task IncrementalRequestWithoutConditions_ReturnsTheFolderListFragment()
    {
        var admin = await AdminWithOneFolderAsync();

        var fragment = await IncrementalAsync(admin, "/");

        Assert.DoesNotContain("<!DOCTYPE html>", fragment);
        Assert.Contains("id=\"search-results\"", fragment);
        Assert.Contains("class=\"folder-overview\"", fragment);
        Assert.DoesNotContain(Marker, fragment);
    }

    [Fact]
    public async Task WithoutAnyFolder_TheOverviewSaysThereIsNothingToView()
    {
        var admin = _factory.CreateBrowserLikeClient();
        await admin.LoginAsAdminAsync();

        var html = await admin.GetStringAsync("/", TestContext.Current.CancellationToken);

        Assert.Contains("class=\"folder-overview\"", html);
        Assert.DoesNotContain("class=\"folder-cards\"", html);
        Assert.Contains("閲覧できるフォルダがありません", html);
    }
}
