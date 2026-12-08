using NowFound.Application.Search;
using NowFound.Web.Models;

namespace NowFound.UnitTests;

public sealed class PagerModelTests
{
    [Fact]
    public void FromSearchPage_CarriesCappedFlag()
    {
        var page = new SearchPage([], 2, 100, SearchLimits.CountLimit, IsTotalCapped: true);

        var pager = PagerModel.From(page, p => $"/?page={p}");

        Assert.True(pager.IsTotalCapped);
        Assert.Equal(SearchLimits.CountLimit, pager.TotalCount);
        Assert.Equal(SearchLimits.CountLimit / 100, pager.TotalPages);
        Assert.Equal("/?page=1", pager.PreviousUrl);
        Assert.Equal("/?page=3", pager.NextUrl);
    }

    [Fact]
    public void FromSearchPage_LastPageWithinLimit_HasNoNextLink()
    {
        var page = new SearchPage([], 100, 100, SearchLimits.CountLimit, IsTotalCapped: true);

        var pager = PagerModel.From(page, p => $"/?page={p}");

        Assert.Null(pager.NextUrl);
        Assert.Equal(SearchLimits.CountLimit, pager.EndItem);
    }

    [Fact]
    public void FromSearchPage_NotCappedByDefault()
    {
        var pager = PagerModel.From(new SearchPage([], 1, 100, 5), p => $"/?page={p}");

        Assert.False(pager.IsTotalCapped);
    }
}
