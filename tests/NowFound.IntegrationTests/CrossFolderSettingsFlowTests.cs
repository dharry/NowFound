using System.Net;
using Microsoft.Extensions.DependencyInjection;
using NowFound.Application.Logging;
using NowFound.Application.Settings;
using NowFound.Domain.Entities;

namespace NowFound.IntegrationTests;

/// <summary>システム設定画面の「フォルダをまたいだ検索を許可する」。</summary>
public sealed class CrossFolderSettingsFlowTests : IDisposable
{
    private readonly WebAppFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private static Task<HttpResponseMessage> SaveAsync(HttpClient admin, bool enabled) =>
        admin.PostFormAsync("/Settings", "/Settings",
        [
            new("PageSize", "100"), new("LogPageSize", "100"), new("AdminListPageSize", "50"),
            new("CrossFolderSearch", enabled ? "true" : "false"),
        ]);

    private async Task<bool> StoredAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IAdminSettingsService>()
            .GetCrossFolderSearchAsync(TestContext.Current.CancellationToken);
    }

    private async Task<IReadOnlyList<OperationLogItem>> ChangeLogsAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var logs = await scope.ServiceProvider.GetRequiredService<IOperationLogService>()
            .SearchAsync(new OperationLogQuery(null, null, OperationType.AdminChange, null, 1, 50), TestContext.Current.CancellationToken);
        return logs.Items.Where(l => l.DetailKey == "Log.Settings.CrossFolderSearchChanged").ToList();
    }

    [Fact]
    public async Task SettingsPage_ShowsTheCheckbox_UncheckedByDefault()
    {
        var admin = _factory.CreateBrowserLikeClient();
        await admin.LoginAsAdminAsync();

        var html = await admin.GetStringAsync("/Settings", TestContext.Current.CancellationToken);

        Assert.Contains("name=\"CrossFolderSearch\"", html);
        Assert.DoesNotContain("name=\"CrossFolderSearch\" type=\"checkbox\" checked", html.Replace("\r\n", " "));
        Assert.False(await StoredAsync());
    }

    [Fact]
    public async Task Saving_StoresTheSetting_AndLogsOnlyWhenItChanges()
    {
        var admin = _factory.CreateBrowserLikeClient();
        await admin.LoginAsAdminAsync();

        var response = await SaveAsync(admin, true);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.True(await StoredAsync());
        Assert.Single(await ChangeLogsAsync());

        await SaveAsync(admin, true);
        Assert.Single(await ChangeLogsAsync());

        await SaveAsync(admin, false);
        Assert.False(await StoredAsync());
        Assert.Equal(2, (await ChangeLogsAsync()).Count);
    }
}
