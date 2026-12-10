using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NowFound.Application.Search;
using NowFound.Application.Settings;
using NowFound.Domain.Entities;
using NowFound.Infrastructure.Data;

namespace NowFound.UnitTests;

/// <summary>検索語の最小文字数（判定と、管理者設定の保存）。</summary>
public class SearchMinLengthSettingsTests
{
    private static SearchCondition C(SearchField field, string? text) => new() { Field = field, Text = text };

    private static SearchMinLengthSettings Settings(int all = 1, int fileName = 1, int folderName = 1, int extension = 1, int owner = 1) =>
        new(all, fileName, folderName, extension, owner);

    [Fact]
    public void Default_HasNoLimit()
    {
        var conditions = new[] { C(SearchField.All, "a"), C(SearchField.FileName, "b"), C(SearchField.Owner, "c") };

        Assert.Empty(SearchMinLengthSettings.Default.FindTooShort(conditions));
        Assert.All(SearchMinLengthSettings.Fields, f => Assert.Equal(1, SearchMinLengthSettings.Default.For(f)));
    }

    [Fact]
    public void FindTooShort_ChecksEachFieldAgainstItsOwnMinimum()
    {
        var settings = Settings(all: 3, fileName: 3, extension: 1);

        Assert.Equal(
            [(SearchField.All, 3), (SearchField.FileName, 3)],
            settings.FindTooShort([C(SearchField.All, "契約"), C(SearchField.FileName, "ab"), C(SearchField.Extension, "js")]));
        Assert.Empty(settings.FindTooShort([C(SearchField.FileName, "abc"), C(SearchField.Extension, "c")]));
    }

    [Fact]
    public void FindTooShort_ReportsEachFieldOnce()
    {
        var tooShort = Settings(fileName: 3).FindTooShort([C(SearchField.FileName, "a"), C(SearchField.FileName, "b")]);

        Assert.Equal([(SearchField.FileName, 3)], tooShort);
    }

    [Theory]
    [InlineData("  ab  ", true)]
    [InlineData(" abc ", false)]
    [InlineData("𠮷野", true)] // サロゲートペアも 1 文字
    [InlineData("𠮷野家", false)]
    public void FindTooShort_CountsTrimmedCharacters(string text, bool tooShort)
    {
        Assert.Equal(tooShort, Settings(fileName: 3).FindTooShort([C(SearchField.FileName, text)]).Count > 0);
    }

    [Theory]
    [InlineData(".js", true)]
    [InlineData("docx, js", true)]
    [InlineData("docx;xlsx", false)]
    [InlineData(".", false)] // 拡張子なしのファイルの指定は対象外
    public void FindTooShort_ChecksEveryExtensionValue(string text, bool tooShort)
    {
        Assert.Equal(tooShort, Settings(extension: 3).FindTooShort([C(SearchField.Extension, text)]).Count > 0);
    }

    [Fact]
    public void FindTooShort_IgnoresEmptyConditionsAndDateOrSize()
    {
        var conditions = new[]
        {
            C(SearchField.FileName, "  "),
            new SearchCondition { Field = SearchField.ModifiedDate, From = new DateTime(2026, 1, 1) },
            new SearchCondition { Field = SearchField.Size, SizeValue = 1 },
        };

        Assert.Empty(Settings(10, 10, 10, 10, 10).FindTooShort(conditions));
    }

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

        Assert.Equal(SearchMinLengthSettings.Default, await service.GetSearchMinLengthAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Set_ThenGet_RoundTrips_AndCanBeUpdated()
    {
        var (host, scope, service) = await CreateAsync();
        await using var _ = host;
        using var __ = scope;
        var ct = TestContext.Current.CancellationToken;

        Assert.True((await service.SetSearchMinLengthAsync(Settings(3, 3, 2, 1, 4), ct)).Succeeded);
        Assert.Equal(Settings(3, 3, 2, 1, 4), await service.GetSearchMinLengthAsync(ct));

        Assert.True((await service.SetSearchMinLengthAsync(Settings(1, 10, 1, 1, 1), ct)).Succeeded);
        Assert.Equal(Settings(1, 10, 1, 1, 1), await service.GetSearchMinLengthAsync(ct));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(SearchMinLengthSettings.Max + 1)]
    public async Task Set_RejectsOutOfRange_AndKeepsTheOldValues(int length)
    {
        var (host, scope, service) = await CreateAsync();
        await using var _ = host;
        using var __ = scope;
        var ct = TestContext.Current.CancellationToken;
        await service.SetSearchMinLengthAsync(Settings(fileName: 3), ct);

        var result = await service.SetSearchMinLengthAsync(Settings(all: 2, owner: length), ct);

        Assert.False(result.Succeeded);
        var error = result.Errors.Single();
        Assert.Equal("Error.Search.MinLengthRange", error.Key);
        Assert.Equal<object?>([SearchMinLengthSettings.Min, SearchMinLengthSettings.Max], error.Args);
        Assert.Equal(Settings(fileName: 3), await service.GetSearchMinLengthAsync(ct));
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("11")]
    public async Task Get_WhenAStoredValueIsBroken_TreatsThatFieldAsUnlimited(string stored)
    {
        var (host, scope, service) = await CreateAsync();
        await using var _ = host;
        using var __ = scope;
        var ct = TestContext.Current.CancellationToken;
        await service.SetSearchMinLengthAsync(Settings(all: 3, fileName: 3), ct);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.SystemSettings.Where(s => s.Key == SystemSetting.SearchMinLengthKeyPrefix + nameof(SearchField.FileName))
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.Value, stored), ct);

        Assert.Equal(Settings(all: 3), await service.GetSearchMinLengthAsync(ct));
    }
}
