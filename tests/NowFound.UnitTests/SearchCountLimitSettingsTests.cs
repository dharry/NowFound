using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NowFound.Application.Search;
using NowFound.Application.Settings;
using NowFound.Domain.Entities;
using NowFound.Infrastructure.Data;

namespace NowFound.UnitTests;

/// <summary>検索のヒット件数を数える上限（管理者設定）。</summary>
public class SearchCountLimitSettingsTests
{
    private static async Task<(TestHost Host, IServiceScope Scope, IAdminSettingsService Service)> CreateAsync()
    {
        var host = await TestHost.CreateAsync();
        var scope = host.Services.CreateScope();
        return (host, scope, scope.ServiceProvider.GetRequiredService<IAdminSettingsService>());
    }

    [Fact]
    public async Task Get_WhenNotConfigured_IsTheDefault()
    {
        var (host, scope, service) = await CreateAsync();
        await using var _ = host;
        using var __ = scope;

        Assert.Equal(SearchLimits.CountLimit, await service.GetSearchCountLimitAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Set_ThenGet_RoundTrips_AndCanBeUpdated()
    {
        var (host, scope, service) = await CreateAsync();
        await using var _ = host;
        using var __ = scope;
        var ct = TestContext.Current.CancellationToken;

        Assert.True((await service.SetSearchCountLimitAsync(5_000, ct)).Succeeded);
        Assert.Equal(5_000, await service.GetSearchCountLimitAsync(ct));

        Assert.True((await service.SetSearchCountLimitAsync(20_000, ct)).Succeeded);
        Assert.Equal(20_000, await service.GetSearchCountLimitAsync(ct));
    }

    [Theory]
    [InlineData(SearchLimits.CountLimitMin)]
    [InlineData(SearchLimits.CountLimitMax)]
    public async Task Set_AcceptsBoundaryValues(int limit)
    {
        var (host, scope, service) = await CreateAsync();
        await using var _ = host;
        using var __ = scope;
        var ct = TestContext.Current.CancellationToken;

        Assert.True((await service.SetSearchCountLimitAsync(limit, ct)).Succeeded);
        Assert.Equal(limit, await service.GetSearchCountLimitAsync(ct));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(SearchLimits.CountLimitMin - 1)]
    [InlineData(SearchLimits.CountLimitMax + 1)]
    public async Task Set_RejectsOutOfRange_AndKeepsTheOldValue(int limit)
    {
        var (host, scope, service) = await CreateAsync();
        await using var _ = host;
        using var __ = scope;
        var ct = TestContext.Current.CancellationToken;
        await service.SetSearchCountLimitAsync(5_000, ct);

        var result = await service.SetSearchCountLimitAsync(limit, ct);

        Assert.False(result.Succeeded);
        var error = result.Errors.Single();
        Assert.Equal("Error.Search.CountLimitRange", error.Key);
        Assert.Equal<object?>([SearchLimits.CountLimitMin, SearchLimits.CountLimitMax], error.Args);
        Assert.Equal(5_000, await service.GetSearchCountLimitAsync(ct));
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("10")]
    [InlineData("99999999")]
    public async Task Get_WhenStoredValueIsBroken_FallsBackToTheDefault(string stored)
    {
        var (host, scope, service) = await CreateAsync();
        await using var _ = host;
        using var __ = scope;
        var ct = TestContext.Current.CancellationToken;
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.SystemSettings.Add(new SystemSetting { Key = SystemSetting.SearchCountLimitKey, Value = stored });
        await db.SaveChangesAsync(ct);

        Assert.Equal(SearchLimits.CountLimit, await service.GetSearchCountLimitAsync(ct));
        Assert.Equal(1, await db.SystemSettings.CountAsync(s => s.Key == SystemSetting.SearchCountLimitKey, ct));
    }
}
