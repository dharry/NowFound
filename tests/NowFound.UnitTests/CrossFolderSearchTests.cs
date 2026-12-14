using Microsoft.Extensions.DependencyInjection;
using NowFound.Application.Search;
using NowFound.Application.Settings;
using NowFound.Application.Users;
using NowFound.Infrastructure.Data;
using NowFound.Infrastructure.Search;
using NowFound.Domain.Entities;

namespace NowFound.UnitTests;

/// <summary>フォルダをまたいだ検索（すべてのフォルダ）。管理者設定、対象フォルダ、件数・ページ・エクスポート。</summary>
public sealed class CrossFolderSearchTests : IAsyncLifetime
{
    private static readonly string[] RootNames = ["alpha", "beta", "gamma", "delta"];

    private TestHost _host = null!;
    private IServiceScope _scope = null!;
    private IAdminSettingsService _settings = null!;
    private ISearchService _search = null!;
    private FilesSeeder _seeder = null!;
    private string _adminId = null!;
    private string _memberId = null!;
    private int _alpha;
    private int _beta;
    private int _gamma;
    private int _delta;

    private static string RootOf(string name) => Path.GetFullPath(Path.Combine(Path.GetTempPath(), "mk-cross-" + name));

    public async ValueTask InitializeAsync()
    {
        _host = await TestHost.CreateAsync();
        _scope = _host.Services.CreateScope();
        var sp = _scope.ServiceProvider;
        _search = sp.GetRequiredService<ISearchService>();
        _settings = sp.GetRequiredService<IAdminSettingsService>();
        var users = sp.GetRequiredService<IUserAdminService>();

        await users.CreateAsync(new CreateUserRequest("member@example.com", "Passw0rd!", false, false));
        var all = await users.ListAsync();
        _adminId = all.Single(u => u.IsAdmin).Id;
        _memberId = all.Single(u => u.Email == "member@example.com").Id;

        // 名前順は Alpha, Beta, Delta, Gamma。Delta は DB がまだない（未収集）。
        foreach (var name in RootNames)
        {
            await _settings.SaveFolderAsync(new FolderEdit { Name = char.ToUpperInvariant(name[0]) + name[1..], Path = RootOf(name) });
        }

        var folders = await _settings.ListFoldersAsync();
        int IdOf(string n) => folders.Single(f => f.Name == n).Id;
        (_alpha, _beta, _gamma, _delta) = (IdOf("Alpha"), IdOf("Beta"), IdOf("Gamma"), IdOf("Delta"));
        await _settings.SaveGroupAsync(new GroupEdit { Name = "G", UserIds = [_memberId], FolderIds = [_alpha, _gamma, _delta] });

        _seeder = new FilesSeeder(_host.FilesFactory);
        var t = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await _seeder.AddAsync(_alpha, RootOf("alpha"), "report-b.txt", "txt", 30, t.AddDays(3), "zed");
        await _seeder.AddAsync(_alpha, RootOf("alpha"), "report-d.docx", "docx", 10, t.AddDays(1), "amy");
        await _seeder.AddAsync(_alpha, Path.Combine(RootOf("alpha"), "sub"), "report-a.txt", "txt", 20, t.AddDays(2));
        await _seeder.AddAsync(_beta, RootOf("beta"), "report-c.txt", "txt", 40, t.AddDays(4), "amy");
        await _seeder.AddAsync(_beta, RootOf("beta"), "report-e.xlsx", "xlsx", 10, t.AddDays(1), "bob");
        await _seeder.AddAsync(_beta, RootOf("beta"), "notes.txt", "txt", 5, t);
        await _seeder.AddAsync(_gamma, RootOf("gamma"), "report-f.txt", "txt", 50, t.AddDays(5), "zed");
        await _seeder.AddAsync(_gamma, Path.Combine(RootOf("gamma"), "sub"), "report-a.txt", "txt", 20, t.AddDays(2), "bob");
        await _seeder.AddAsync(_gamma, RootOf("gamma"), "reports", isDirectory: true);
    }

    public async ValueTask DisposeAsync()
    {
        await _seeder.DisposeAsync();
        _scope.Dispose();
        await _host.DisposeAsync();
    }

    private static SearchCondition Name(string text) => new() { Field = SearchField.FileName, Text = text };

    private SearchRequest Request(
        string userId, bool isAdmin, int? folderId, int page = 1, SearchSortKey sort = SearchSortKey.Path, bool desc = false) =>
        new(userId, isAdmin, [Name("report")], SearchOperator.And, folderId, null, page, sort, desc);

    private Task EnableAsync() => _settings.SetCrossFolderSearchAsync(true, TestContext.Current.CancellationToken);

    private static List<string> Paths(SearchPage page) => [.. page.Items.Select(i => i.FullPath)];

    [Fact]
    public async Task Setting_DefaultsToOff_AndCanBeToggled()
    {
        Assert.False(await _settings.GetCrossFolderSearchAsync(TestContext.Current.CancellationToken));
        await EnableAsync();
        Assert.True(await _settings.GetCrossFolderSearchAsync(TestContext.Current.CancellationToken));
        await _settings.SetCrossFolderSearchAsync(false, TestContext.Current.CancellationToken);
        Assert.False(await _settings.GetCrossFolderSearchAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task WhenSettingIsOff_AllFoldersReturnsNothing()
    {
        var page = await _search.SearchAsync(Request(_adminId, true, null), TestContext.Current.CancellationToken);

        Assert.Empty(page.Items);
        Assert.Equal(0, page.TotalCount);
        Assert.True(page.IsCrossFolder);
        Assert.Empty(await Collect(Request(_adminId, true, null), 100));
    }

    [Fact]
    public async Task Admin_SearchesEveryFolder_AndListsFoldersWithoutADatabase()
    {
        await EnableAsync();

        var page = await _search.SearchAsync(Request(_adminId, true, null), TestContext.Current.CancellationToken);

        Assert.True(page.IsCrossFolder);
        Assert.False(page.NotIndexed);
        Assert.Equal(8, page.TotalCount); // 3 + 2 + 3（フォルダ reports も名前に report を含む）
        Assert.Equal(["Delta"], page.NotIndexedFolders);
        Assert.Contains(page.Items, i => i.SearchFolderId == _alpha);
        Assert.Contains(page.Items, i => i.SearchFolderId == _beta);
        Assert.Contains(page.Items, i => i.SearchFolderId == _gamma);
    }

    [Fact]
    public async Task Member_SearchesOnlyTheFoldersTheyCanView()
    {
        await EnableAsync();

        var page = await _search.SearchAsync(Request(_memberId, false, null), TestContext.Current.CancellationToken);

        Assert.All(page.Items, i => Assert.NotEqual(_beta, i.SearchFolderId));
        Assert.Equal(6, page.TotalCount); // Alpha 3 + Gamma 3
    }

    [Fact]
    public async Task SpecifyingAFolder_StillSearchesOnlyThatFolder_EvenWhenAllowed()
    {
        await EnableAsync();

        var page = await _search.SearchAsync(Request(_adminId, true, _beta), TestContext.Current.CancellationToken);

        Assert.False(page.IsCrossFolder);
        Assert.Equal(2, page.TotalCount);
        Assert.All(page.Items, i => Assert.Equal(_beta, i.SearchFolderId));
    }

    public static TheoryData<SearchSortKey, bool> SortCases()
    {
        var data = new TheoryData<SearchSortKey, bool>();
        foreach (var key in Enum.GetValues<SearchSortKey>())
        {
            data.Add(key, false);
            data.Add(key, true);
        }

        return data;
    }

    /// <summary>フォルダをまたいだ並べ替え（メモリ上）が、同じ内容を 1 つの DB に入れて SQL で並べた結果と一致する。</summary>
    [Theory]
    [MemberData(nameof(SortCases))]
    public async Task CrossFolderOrder_MatchesASingleDatabaseSortedBySql(SearchSortKey key, bool desc)
    {
        await EnableAsync();

        // 基準のフォルダ（Combined）を作る前に、すべてのフォルダを検索する（作ると Combined も対象になり二重に数える）。
        var cross = await _search.SearchAsync(Request(_adminId, true, null, 1, key, desc), TestContext.Current.CancellationToken);
        var combined = await BuildCombinedFolderAsync();
        var expected = await _search.SearchAsync(Request(_adminId, true, combined, 1, key, desc), TestContext.Current.CancellationToken);

        Assert.Equal(expected.TotalCount, cross.TotalCount);
        Assert.Equal(expected.Items.Select(i => i.FullPath), cross.Items.Select(i => i.FullPath));
    }

    [Fact]
    public async Task Pages_ContinueAcrossFolderBoundaries_WithoutGapsOrDuplicates()
    {
        await EnableAsync();
        await _settings.SetDefaultPageSizeAsync(2, TestContext.Current.CancellationToken);

        var all = new List<string>();
        for (var p = 1; p <= 4; p++)
        {
            var page = await _search.SearchAsync(Request(_adminId, true, null, p, SearchSortKey.Size), TestContext.Current.CancellationToken);
            Assert.Equal(8, page.TotalCount);
            all.AddRange(Paths(page));
        }

        var whole = await _settings.SetDefaultPageSizeAsync(100, TestContext.Current.CancellationToken);
        Assert.True(whole.Succeeded);
        var expected = Paths(await _search.SearchAsync(Request(_adminId, true, null, 1, SearchSortKey.Size), TestContext.Current.CancellationToken));
        Assert.Equal(expected, all);
        Assert.Equal(8, all.Distinct().Count());
        Assert.Empty((await _search.SearchAsync(Request(_adminId, true, null, 5), TestContext.Current.CancellationToken)).Items);
    }

    [Fact]
    public async Task OverTheLimit_ConcatenatesFoldersInOrder_AndStopsOpeningDatabases()
    {
        await EnableAsync();
        var factory = new RecordingFactory(_host.FilesFactory);
        var search = new SearchService(
            _scope.ServiceProvider.GetRequiredService<AppDbContext>(), factory, _settings) { CountLimit = 3 };

        // 上限 3 件: Alpha の 3 件のあと、Beta の 1 件で上限 + 1 に届く。Delta・Gamma は開かない。
        var first = await search.SearchAsync(Request(_adminId, true, null), TestContext.Current.CancellationToken);

        Assert.True(first.IsTotalCapped);
        Assert.True(first.IsUnsorted);
        Assert.Equal(3, first.TotalCount);
        Assert.Equal(3, first.Items.Count);
        Assert.All(first.Items, i => Assert.Equal(_alpha, i.SearchFolderId));
        Assert.DoesNotContain(_gamma, factory.Opened);
    }

    [Fact]
    public async Task OverTheLimit_PageAcrossAFolderBoundary_TakesTheTailOfOneAndTheHeadOfTheNext()
    {
        await EnableAsync();
        await _settings.SetDefaultPageSizeAsync(2, TestContext.Current.CancellationToken);
        var search = new SearchService(
            _scope.ServiceProvider.GetRequiredService<AppDbContext>(), _host.FilesFactory, _settings) { CountLimit = 5 };

        var p1 = await search.SearchAsync(Request(_adminId, true, null, 1), TestContext.Current.CancellationToken);
        var p2 = await search.SearchAsync(Request(_adminId, true, null, 2), TestContext.Current.CancellationToken);
        var p3 = await search.SearchAsync(Request(_adminId, true, null, 3), TestContext.Current.CancellationToken);
        var p4 = await search.SearchAsync(Request(_adminId, true, null, 4), TestContext.Current.CancellationToken);

        Assert.True(p1.IsTotalCapped);
        Assert.Equal(5, p1.TotalCount);
        Assert.Equal([2, 2, 1], [p1.Items.Count, p2.Items.Count, p3.Items.Count]);
        Assert.Empty(p4.Items);

        // Alpha 3 件の後に Beta が続く。
        var folders = new[] { p1, p2, p3 }.SelectMany(p => p.Items).Select(i => i.SearchFolderId).ToList();
        Assert.Equal([_alpha, _alpha, _alpha, _beta, _beta], folders);
        var all = new[] { p1, p2, p3 }.SelectMany(p => p.Items).Select(i => i.FullPath).ToList();
        Assert.Equal(5, all.Distinct().Count());
    }

    [Fact]
    public async Task OverTheLimit_PageSizeLargerThanTheLimit_ReturnsOnlyTheLimit()
    {
        await EnableAsync();
        await _settings.SetDefaultPageSizeAsync(10, TestContext.Current.CancellationToken);
        var search = new SearchService(
            _scope.ServiceProvider.GetRequiredService<AppDbContext>(), _host.FilesFactory, _settings) { CountLimit = 5 };

        var page = await search.SearchAsync(Request(_adminId, true, null), TestContext.Current.CancellationToken);

        Assert.True(page.IsTotalCapped);
        Assert.Equal(5, page.Items.Count);
    }

    public static TheoryData<SearchSortKey, bool> ExportCases() => SortCases();

    [Theory]
    [MemberData(nameof(ExportCases))]
    public async Task Export_MergesFoldersIntoOneSortedStream(SearchSortKey key, bool desc)
    {
        await EnableAsync();

        var cross = await Collect(Request(_adminId, true, null, 1, key, desc), 1000);
        var combined = await BuildCombinedFolderAsync();
        var expected = await Collect(Request(_adminId, true, combined, 1, key, desc), 1000);

        Assert.Equal(expected.Select(i => i.FullPath), cross.Select(i => i.FullPath));
    }

    [Theory]
    [MemberData(nameof(ExportCases))]
    public async Task EveryPage_IsTheMatchingSliceOfTheExport(SearchSortKey key, bool desc)
    {
        await EnableAsync();
        await _settings.SetDefaultPageSizeAsync(3, TestContext.Current.CancellationToken);
        var exported = (await Collect(Request(_adminId, true, null, 1, key, desc), 1000)).Select(i => i.FullPath).ToList();

        var pages = new List<string>();
        for (var p = 1; p <= 3; p++)
        {
            var page = await _search.SearchAsync(Request(_adminId, true, null, p, key, desc), TestContext.Current.CancellationToken);
            Assert.Equal(exported.Skip((p - 1) * 3).Take(3), page.Items.Select(i => i.FullPath));
            pages.AddRange(page.Items.Select(i => i.FullPath));
        }

        Assert.Equal(exported, pages);
    }

    [Fact]
    public async Task Export_StopsAtMaxRows()
    {
        await EnableAsync();

        var rows = await Collect(Request(_adminId, true, null, 1, SearchSortKey.Size), 4);

        Assert.Equal(4, rows.Count);
        var full = await Collect(Request(_adminId, true, null, 1, SearchSortKey.Size), 100);
        Assert.Equal(full.Take(4).Select(i => i.FullPath), rows.Select(i => i.FullPath));
    }

    private async Task<List<SearchResultItem>> Collect(SearchRequest request, int max)
    {
        var list = new List<SearchResultItem>();
        await foreach (var item in _search.ExportAsync(request, max, TestContext.Current.CancellationToken))
        {
            list.Add(item);
        }

        return list;
    }

    /// <summary>Alpha・Beta・Gamma の中身を 1 つのフォルダ（DB）にまとめた検索対象フォルダを作る。SQL の並べ替えの基準にする。</summary>
    private async Task<int> BuildCombinedFolderAsync()
    {
        var root = RootOf("combined");
        await _settings.SaveFolderAsync(new FolderEdit { Name = "Combined", Path = root });
        var id = (await _settings.ListFoldersAsync()).Single(f => f.Name == "Combined").Id;
        foreach (var source in new[] { _alpha, _beta, _gamma })
        {
            await using var db = _host.FilesFactory.OpenForRead(source)!;
            var rows = db.Files.Select(f => new
            {
                Folder = f.Directory!.Path, f.Name, f.IsDirectory, f.Size, f.Extension,
                Owner = f.Owner == null ? null : f.Owner.Name, f.ModifiedAt,
            }).ToList();
            foreach (var r in rows)
            {
                await _seeder.AddAsync(id, r.Folder, r.Name, r.Extension, r.Size, r.ModifiedAt, r.Owner, r.IsDirectory);
            }
        }

        return id;
    }

    /// <summary>開いた DB の検索対象フォルダ Id を記録する。</summary>
    private sealed class RecordingFactory(IFilesDbFactory inner) : IFilesDbFactory
    {
        public List<int> Opened { get; } = [];

        public string Directory => inner.Directory;

        public string PathFor(int searchFolderId) => inner.PathFor(searchFolderId);

        public bool Exists(int searchFolderId) => inner.Exists(searchFolderId);

        public IReadOnlyList<int> ExistingFolderIds() => inner.ExistingFolderIds();

        public FilesDbContext? OpenForRead(int searchFolderId)
        {
            Opened.Add(searchFolderId);
            return inner.OpenForRead(searchFolderId);
        }

        public Task<FilesDbContext> OpenForWriteAsync(int searchFolderId, CancellationToken ct = default) =>
            inner.OpenForWriteAsync(searchFolderId, ct);

        public void Delete(int searchFolderId) => inner.Delete(searchFolderId);
    }
}
