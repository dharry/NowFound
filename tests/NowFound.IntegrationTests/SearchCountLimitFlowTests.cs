using System.Net;
using Microsoft.Extensions.DependencyInjection;
using NowFound.Application.Logging;
using NowFound.Application.Search;
using NowFound.Application.Settings;
using NowFound.Domain.Entities;

namespace NowFound.IntegrationTests;

/// <summary>システム設定画面の「検索件数の上限」。</summary>
public sealed class SearchCountLimitFlowTests : IDisposable
{
    private readonly WebAppFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private static Task<HttpResponseMessage> SaveAsync(HttpClient admin, string countLimit) =>
        admin.PostFormAsync("/Settings", "/Settings",
        [
            new("PageSize", "100"), new("LogPageSize", "100"), new("AdminListPageSize", "50"), new("SearchCountLimit", countLimit),
        ]);

    private async Task<int> StoredLimitAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IAdminSettingsService>()
            .GetSearchCountLimitAsync(TestContext.Current.CancellationToken);
    }

    private async Task<IReadOnlyList<OperationLogItem>> AdminChangeLogsAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var logs = await scope.ServiceProvider.GetRequiredService<IOperationLogService>()
            .SearchAsync(new OperationLogQuery(null, null, OperationType.AdminChange, null, 1, 50), TestContext.Current.CancellationToken);
        return logs.Items;
    }

    [Fact]
    public async Task SettingsPage_ShowsTheLimitWithItsDefault()
    {
        var admin = _factory.CreateBrowserLikeClient();
        await admin.LoginAsAdminAsync();

        var html = await admin.GetStringAsync("/Settings", TestContext.Current.CancellationToken);

        Assert.Contains("name=\"SearchCountLimit\"", html);
        Assert.Contains($"value=\"{SearchLimits.CountLimit}\"", html);
        Assert.Contains($"min=\"{SearchLimits.CountLimitMin}\"", html);
        Assert.Contains($"max=\"{SearchLimits.CountLimitMax}\"", html);
    }

    [Fact]
    public async Task Saving_StoresTheLimit_AndWritesTheOperationLogOnlyWhenChanged()
    {
        var admin = _factory.CreateBrowserLikeClient();
        await admin.LoginAsAdminAsync();

        var response = await SaveAsync(admin, "5000");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(5_000, await StoredLimitAsync());
        Assert.Single(await AdminChangeLogsAsync(), l => l.DetailKey == "Log.Settings.SearchCountLimitChanged");

        // 同じ値のまま保存しても、上限の変更としては記録しない。
        await SaveAsync(admin, "5000");
        Assert.Single(await AdminChangeLogsAsync(), l => l.DetailKey == "Log.Settings.SearchCountLimitChanged");
    }

    [Theory]
    [InlineData("999")]
    [InlineData("100001")]
    public async Task Saving_RejectsAnOutOfRangeLimit(string countLimit)
    {
        var admin = _factory.CreateBrowserLikeClient();
        await admin.LoginAsAdminAsync();

        var response = await SaveAsync(admin, countLimit);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("validation-summary-errors", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(SearchLimits.CountLimit, await StoredLimitAsync());
    }
}
