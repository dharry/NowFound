using System.Net;
using Microsoft.Extensions.DependencyInjection;
using NowFound.Application.Logging;
using NowFound.Application.Search;
using NowFound.Application.Settings;
using NowFound.Domain.Entities;

namespace NowFound.IntegrationTests;

/// <summary>検索語の最小文字数（システム設定画面での設定と、検索画面での扱い）。</summary>
public sealed class SearchMinLengthFlowTests : IDisposable
{
    private readonly WebAppFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private static readonly string[] FieldNames =
        ["MinLengthAll", "MinLengthFileName", "MinLengthFolderName", "MinLengthExtension", "MinLengthOwner"];

    private async Task<HttpClient> AdminAsync()
    {
        var admin = _factory.CreateBrowserLikeClient();
        await admin.LoginAsAdminAsync();
        return admin;
    }

    private static Task<HttpResponseMessage> SaveAsync(HttpClient admin, params string[] lengths) =>
        admin.PostFormAsync("/Settings", "/Settings",
        [
            new("PageSize", "100"), new("LogPageSize", "100"), new("AdminListPageSize", "50"),
            .. FieldNames.Zip(lengths, (name, value) => new KeyValuePair<string, string>(name, value)),
        ]);

    private async Task<SearchMinLengthSettings> StoredAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IAdminSettingsService>()
            .GetSearchMinLengthAsync(TestContext.Current.CancellationToken);
    }

    private async Task<IReadOnlyList<OperationLogItem>> LogsAsync(OperationType operation)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var logs = await scope.ServiceProvider.GetRequiredService<IOperationLogService>()
            .SearchAsync(new OperationLogQuery(null, null, operation, null, 1, 50), TestContext.Current.CancellationToken);
        return logs.Items;
    }

    private async Task RequireFileNameLengthAsync(int length)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IAdminSettingsService>()
            .SetSearchMinLengthAsync(SearchMinLengthSettings.Default with { All = length, FileName = length }, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task SettingsPage_ShowsAnInputForEachField()
    {
        var admin = await AdminAsync();

        var html = await admin.GetStringAsync("/Settings", TestContext.Current.CancellationToken);

        Assert.Contains("class=\"min-length-table\"", html);
        Assert.All(FieldNames, name => Assert.Contains($"name=\"{name}\" value=\"1\"", html));
    }

    [Fact]
    public async Task Saving_StoresTheLengths_AndWritesTheOperationLogOnlyWhenChanged()
    {
        var admin = await AdminAsync();

        var response = await SaveAsync(admin, "3", "3", "2", "1", "1");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(new SearchMinLengthSettings(3, 3, 2, 1, 1), await StoredAsync());
        var html = await admin.GetStringAsync("/Settings", TestContext.Current.CancellationToken);
        Assert.Contains("name=\"MinLengthFileName\" value=\"3\"", html);
        Assert.Single(await LogsAsync(OperationType.AdminChange), l => l.DetailKey == "Log.Settings.SearchMinLengthChanged");

        await SaveAsync(admin, "3", "3", "2", "1", "1");
        Assert.Single(await LogsAsync(OperationType.AdminChange), l => l.DetailKey == "Log.Settings.SearchMinLengthChanged");
    }

    [Theory]
    [InlineData("0")]
    [InlineData("11")]
    public async Task Saving_RejectsAnOutOfRangeLength(string length)
    {
        var admin = await AdminAsync();

        var response = await SaveAsync(admin, "3", length, "1", "1", "1");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("validation-summary-errors", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(SearchMinLengthSettings.Default, await StoredAsync());
    }

    [Fact]
    public async Task Search_WithATooShortTerm_ShowsAWarning_AndIsNotLogged()
    {
        var admin = await AdminAsync();
        await admin.SetLanguageAsync("en");
        await RequireFileNameLengthAsync(3);

        var html = await admin.GetStringAsync("/?FolderId=1&Conditions[0].Field=FileName&Conditions[0].Text=ab", TestContext.Current.CancellationToken);

        Assert.Contains("Enter at least 3 characters for File name.", html);
        Assert.DoesNotContain(await LogsAsync(OperationType.Search), l => true);
    }

    [Fact]
    public async Task Search_WithAShortExtension_IsNotLimitedWhenOnlyNamesAreLimited()
    {
        var admin = await AdminAsync();
        await RequireFileNameLengthAsync(3);
        var root = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
        await admin.PostFormAsync("/Folders/Save", "/Folders/Create", [new("Name", "Temp"), new("Path", root)]);

        var html = await admin.GetStringAsync("/?FolderId=1&Conditions[0].Field=Extension&Conditions[0].Text=js", TestContext.Current.CancellationToken);

        Assert.DoesNotContain("role=\"alert\"", html);
        Assert.Single(await LogsAsync(OperationType.Search));
    }

    [Fact]
    public async Task IncrementalSearch_WithATooShortTerm_ShowsAHintInsteadOfAWarning()
    {
        var admin = await AdminAsync();
        await RequireFileNameLengthAsync(3);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/?FolderId=1&Conditions[0].Field=All&Conditions[0].Text=ab");
        request.Headers.Add(Web.Controllers.HomeController.IncrementalHeader, "1");

        var response = await admin.SendAsync(request, TestContext.Current.CancellationToken);
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("hint-notice", html);
        Assert.DoesNotContain("role=\"alert\"", html);
    }

    [Fact]
    public async Task Export_WithATooShortTerm_IsRejected()
    {
        var admin = await AdminAsync();
        await RequireFileNameLengthAsync(3);

        var response = await admin.GetAsync("/Home/Export?Conditions[0].Field=FileName&Conditions[0].Text=ab", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
