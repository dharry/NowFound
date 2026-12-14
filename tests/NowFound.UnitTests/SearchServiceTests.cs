using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NowFound.Application.Search;
using NowFound.Application.Settings;
using NowFound.Application.Users;
using NowFound.Domain.Entities;
using NowFound.Infrastructure.Data;
using NowFound.Infrastructure.Search;

namespace NowFound.UnitTests;

public sealed class SearchServiceTests : IAsyncLifetime
{
    private static readonly string Root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "mk-search"));
    private static readonly string OtherRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "mk-other"));

    private TestHost _host = null!;
    private IServiceScope _scope = null!;
    private ISearchService _search = null!;
    private string _adminId = null!;
    private string _memberId = null!;
    private string _outsiderId = null!;
    private int _folderId;
    private int _otherFolderId;
    private FilesSeeder _seeder = null!;

    private static string P(string root, params string[] parts) => Path.Combine([root, .. parts]);

    public async ValueTask InitializeAsync()
    {
        _host = await TestHost.CreateAsync();
        _scope = _host.Services.CreateScope();
        var sp = _scope.ServiceProvider;
        _search = sp.GetRequiredService<ISearchService>();
        var users = sp.GetRequiredService<IUserAdminService>();
        var settings = sp.GetRequiredService<IAdminSettingsService>();

        await users.CreateAsync(new CreateUserRequest("member@example.com", "Passw0rd!", false, false));
        await users.CreateAsync(new CreateUserRequest("outsider@example.com", "Passw0rd!", false, false));
        var all = await users.ListAsync();
        _adminId = all.Single(u => u.IsAdmin).Id;
        _memberId = all.Single(u => u.Email == "member@example.com").Id;
        _outsiderId = all.Single(u => u.Email == "outsider@example.com").Id;

        await settings.SaveFolderAsync(new FolderEdit { Name = "Main", Path = Root });
        await settings.SaveFolderAsync(new FolderEdit { Name = "Other", Path = OtherRoot });
        var folders = await settings.ListFoldersAsync();
        _folderId = folders.Single(f => f.Name == "Main").Id;
        _otherFolderId = folders.Single(f => f.Name == "Other").Id;
        await settings.SaveGroupAsync(new GroupEdit { Name = "G", UserIds = [_memberId], FolderIds = [_folderId] });

        var seeder = _seeder = new FilesSeeder(sp.GetRequiredService<IFilesDbFactory>());
        await seeder.AddAsync(_folderId, Root, "report-2026.xlsx", "xlsx", 100, Utc(2026, 1, 10), "alice");
        await seeder.AddAsync(_folderId, Root, "memo.txt", "txt", 5, Utc(2026, 3, 1), "bob");
        await seeder.AddAsync(_folderId, P(Root, "reports"), "summary.docx", "docx", 50, Utc(2026, 2, 1), "alice");
        await seeder.AddAsync(_folderId, P(Root, "reports", "old"), "a.txt", "txt", 1, Utc(2025, 5, 1));
        await seeder.AddAsync(_folderId, Root, "reports", isDirectory: true);
        await seeder.AddAsync(_folderId, P(Root, "reports"), "old", isDirectory: true);
        await seeder.AddAsync(_folderId, Root, "secret-report.txt", "txt", 9, Utc(2026, 4, 1));

        // 検索対象フォルダごとに DB が別。割り当てのないフォルダ（Other）の DB には、別のエントリを置く。
        await seeder.AddAsync(_otherFolderId, OtherRoot, "hidden-file.txt", "txt", 9, Utc(2026, 4, 1));
    }

    private static DateTime Utc(int year, int month, int day) => new(year, month, day, 0, 0, 0, DateTimeKind.Utc);

    public async ValueTask DisposeAsync()
    {
        await _seeder.DisposeAsync();
        _scope.Dispose();
        await _host.DisposeAsync();
    }

    private static SearchCondition C(SearchField field, string? text = null, DateTime? from = null, DateTime? to = null) =>
        new() { Field = field, Text = text, From = from, To = to };

    /// <summary>検索は必ず 1 つの検索対象フォルダの DB を引く。フォルダを省略したときは Main フォルダ。</summary>
    private async Task<List<string>> NamesAsync(
        string userId, bool isAdmin, SearchOperator op, int? folderId = null, string? path = null, params SearchCondition[] conditions)
    {
        var page = await _search.SearchAsync(new SearchRequest(userId, isAdmin, conditions, op, folderId ?? _folderId, path, 1));
        return page.Items.Select(i => i.Name).OrderBy(n => n).ToList();
    }

    [Fact]
    public async Task Search_ReportsElapsedTime_ForHitsAndForNoHits()
    {
        var hit = await _search.SearchAsync(new SearchRequest(_adminId, true, [C(SearchField.FileName, "report")], SearchOperator.And, _folderId, null, 1), TestContext.Current.CancellationToken);
        var none = await _search.SearchAsync(new SearchRequest(_adminId, true, [C(SearchField.FileName, "no-such-file-zzz")], SearchOperator.And, _folderId, null, 1), TestContext.Current.CancellationToken);

        Assert.NotNull(hit.Elapsed);
        Assert.True(hit.Elapsed > TimeSpan.Zero);
        Assert.Equal(0, none.TotalCount);
        Assert.NotNull(none.Elapsed);
    }

    [Fact]
    public async Task Admin_NoConditions_SeesEverythingInTheFolder_AndInTheOtherFolderDatabase()
    {
        Assert.Equal(7, (await NamesAsync(_adminId, true, SearchOperator.And)).Count);
        Assert.Equal(["hidden-file.txt"], await NamesAsync(_adminId, true, SearchOperator.And, _otherFolderId));
    }

    [Fact]
    public async Task Member_SeesOnlyAssignedFolders_Outsider_SeesNothing()
    {
        var member = await NamesAsync(_memberId, false, SearchOperator.And, _folderId, null, C(SearchField.FileName, "report"));
        Assert.Contains("report-2026.xlsx", member);
        Assert.DoesNotContain("hidden-file.txt", await NamesAsync(_memberId, false, SearchOperator.And, _otherFolderId));

        Assert.Empty(await NamesAsync(_outsiderId, false, SearchOperator.And));
        Assert.Empty(await _search.GetAccessibleFoldersAsync(_outsiderId, false, TestContext.Current.CancellationToken));
        Assert.Single(await _search.GetAccessibleFoldersAsync(_memberId, false, TestContext.Current.CancellationToken));
        Assert.Equal(2, (await _search.GetAccessibleFoldersAsync(_adminId, true, TestContext.Current.CancellationToken)).Count);
    }

    [Fact]
    public async Task Member_RequestingForbiddenFolder_ReturnsEmpty()
    {
        Assert.Empty(await NamesAsync(_memberId, false, SearchOperator.And, _otherFolderId));
        Assert.Empty(await _search.GetSubFoldersAsync(_memberId, false, _otherFolderId, null, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task FileName_Fts_PartialMatchIsCaseInsensitive()
    {
        var names = await NamesAsync(_adminId, true, SearchOperator.And, _folderId, null, C(SearchField.FileName, "REPORT"));

        Assert.Equal(["report-2026.xlsx", "reports", "secret-report.txt"], names);
    }

    [Fact]
    public async Task FileName_ShortTerm_UsesLike()
    {
        var names = await NamesAsync(_adminId, true, SearchOperator.And, _folderId, null, C(SearchField.FileName, "me"));

        Assert.Equal(["memo.txt"], names);
    }

    [Fact]
    public async Task FileName_QuoteAndLikeWildcardsAreTreatedLiterally()
    {
        Assert.Empty(await NamesAsync(_adminId, true, SearchOperator.And, _folderId, null, C(SearchField.FileName, "\"report")));
        Assert.Empty(await NamesAsync(_adminId, true, SearchOperator.And, _folderId, null, C(SearchField.FileName, "%")));
        Assert.Empty(await NamesAsync(_adminId, true, SearchOperator.And, _folderId, null, C(SearchField.FileName, "_")));
    }

    [Fact]
    public async Task FolderName_MatchesFolderPath()
    {
        var names = await NamesAsync(_adminId, true, SearchOperator.And, _folderId, null, C(SearchField.FolderName, "reports"));

        Assert.Equal(["a.txt", "old", "summary.docx"], names);
    }

    [Fact]
    public async Task Extension_AcceptsMultipleWithDots()
    {
        var names = await NamesAsync(_adminId, true, SearchOperator.And, _folderId, null, C(SearchField.Extension, ".XLSX, docx"));

        Assert.Equal(["report-2026.xlsx", "summary.docx"], names);
    }

    [Fact]
    public async Task All_MatchesNameFolderAndExtension()
    {
        var byExt = await NamesAsync(_adminId, true, SearchOperator.And, _folderId, null, C(SearchField.All, "docx"));
        var byFolder = await NamesAsync(_adminId, true, SearchOperator.And, _folderId, null, C(SearchField.All, "old"));

        Assert.Equal(["summary.docx"], byExt);
        Assert.Equal(["a.txt", "old"], byFolder);
    }

    [Fact]
    public async Task DateRange_IsInclusiveOfEndDay()
    {
        var names = await NamesAsync(_adminId, true, SearchOperator.And, _folderId, null,
            C(SearchField.ModifiedDate, from: new DateTime(2026, 1, 10), to: new DateTime(2026, 2, 1)));

        Assert.Equal(["report-2026.xlsx", "summary.docx"], names);
    }

    [Fact]
    public async Task And_NarrowsAndOr_Widens()
    {
        SearchCondition[] conditions = [C(SearchField.FileName, "report"), C(SearchField.Extension, "txt")];

        var and = await NamesAsync(_adminId, true, SearchOperator.And, _folderId, null, conditions);
        var or = await NamesAsync(_adminId, true, SearchOperator.Or, _folderId, null, conditions);

        Assert.Equal(["secret-report.txt"], and);
        Assert.Equal(["a.txt", "memo.txt", "report-2026.xlsx", "reports", "secret-report.txt"], or);
    }

    [Fact]
    public async Task EmptyConditions_AreIgnored()
    {
        var names = await NamesAsync(_adminId, true, SearchOperator.And, _folderId, null,
            C(SearchField.FileName, "  "), C(SearchField.ModifiedDate), C(SearchField.Extension, "txt"));

        Assert.Equal(["a.txt", "memo.txt", "secret-report.txt"], names);
    }

    [Fact]
    public async Task FolderScope_RestrictsToSubtree()
    {
        var names = await NamesAsync(_adminId, true, SearchOperator.And, _folderId, P(Root, "reports"));

        Assert.Equal(["a.txt", "old", "reports", "summary.docx"], names);
    }

    [Fact]
    public async Task FolderScope_OutsideRoot_ReturnsEmpty()
    {
        Assert.Empty(await NamesAsync(_adminId, true, SearchOperator.And, _folderId, P(OtherRoot)));
        Assert.Empty(await _search.GetSubFoldersAsync(_adminId, true, _folderId, P(OtherRoot), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SubFolders_ListsDirectChildrenOnly()
    {
        var top = await _search.GetSubFoldersAsync(_memberId, false, _folderId, null, TestContext.Current.CancellationToken);
        var nested = await _search.GetSubFoldersAsync(_memberId, false, _folderId, P(Root, "reports"), TestContext.Current.CancellationToken);

        Assert.Equal(["reports"], top.Select(s => s.Name));
        Assert.Equal(["old"], nested.Select(s => s.Name));
        Assert.Equal(P(Root, "reports", "old"), nested.Single().Path);
    }

    private async Task<List<string>> SortedNamesAsync(SearchSortKey key, bool descending)
    {
        var page = await _search.SearchAsync(new SearchRequest(
            _adminId, true, [C(SearchField.Extension, "txt,xlsx,docx")], SearchOperator.And, _folderId, null, 1, key, descending));
        return page.Items.Select(i => i.Name).ToList();
    }

    [Fact]
    public async Task Sort_ByColumn_AscendingAndDescending()
    {
        Assert.Equal(["a.txt", "memo.txt", "report-2026.xlsx", "secret-report.txt", "summary.docx"], await SortedNamesAsync(SearchSortKey.Name, false));
        Assert.Equal(["summary.docx", "secret-report.txt", "report-2026.xlsx", "memo.txt", "a.txt"], await SortedNamesAsync(SearchSortKey.Name, true));
        Assert.Equal(["a.txt", "memo.txt", "secret-report.txt", "summary.docx", "report-2026.xlsx"], await SortedNamesAsync(SearchSortKey.Size, false));
        Assert.Equal(["report-2026.xlsx", "summary.docx", "secret-report.txt", "memo.txt", "a.txt"], await SortedNamesAsync(SearchSortKey.Size, true));
        Assert.Equal(["a.txt", "report-2026.xlsx", "summary.docx", "memo.txt", "secret-report.txt"], await SortedNamesAsync(SearchSortKey.Modified, false));
        Assert.Equal(["secret-report.txt", "memo.txt", "summary.docx", "report-2026.xlsx", "a.txt"], await SortedNamesAsync(SearchSortKey.Modified, true));

        var byExtension = await _search.SearchAsync(new SearchRequest(
            _adminId, true, [C(SearchField.Extension, "txt,xlsx,docx")], SearchOperator.And, _folderId, null, 1, SearchSortKey.Extension, false), TestContext.Current.CancellationToken);
        Assert.Equal(["docx", "txt", "txt", "txt", "xlsx"], byExtension.Items.Select(i => i.Extension));
    }

    [Fact]
    public async Task Sort_FolderColumn_OrdersByFolderPathThenFullPath()
    {
        var names = await SortedNamesAsync(SearchSortKey.Folder, false);

        // Root 直下 → reports → reports/old の順（フォルダパス昇順）。
        Assert.Equal(["memo.txt", "report-2026.xlsx", "secret-report.txt", "summary.docx", "a.txt"], names);
    }

    [Fact]
    public async Task Owner_IsReadFromOwnersTable_AndSortableWithNullsFirst()
    {
        var page = await _search.SearchAsync(new SearchRequest(
            _adminId, true, [C(SearchField.Extension, "txt,xlsx,docx")], SearchOperator.And, _folderId, null, 1, SearchSortKey.Owner, false), TestContext.Current.CancellationToken);

        Assert.Equal(
            [("secret-report.txt", null), ("a.txt", null), ("report-2026.xlsx", "alice"), ("summary.docx", "alice"), ("memo.txt", "bob")],
            page.Items.Select(i => (i.Name, i.Owner)));

        var descending = await _search.SearchAsync(new SearchRequest(
            _adminId, true, [C(SearchField.Extension, "txt,xlsx,docx")], SearchOperator.And, _folderId, null, 1, SearchSortKey.Owner, true), TestContext.Current.CancellationToken);
        Assert.Equal("memo.txt", descending.Items.First().Name);
    }

    [Fact]
    public async Task Sort_AppliesAcrossPages()
    {
        var users = _scope.ServiceProvider.GetRequiredService<IUserAdminService>();
        await users.SetPageSizeAsync(_adminId, 2, TestContext.Current.CancellationToken);

        var page2 = await _search.SearchAsync(new SearchRequest(
            _adminId, true, [C(SearchField.Extension, "txt,xlsx,docx")], SearchOperator.And, _folderId, null, 2, SearchSortKey.Size, true), TestContext.Current.CancellationToken);

        Assert.Equal(["secret-report.txt", "memo.txt"], page2.Items.Select(i => i.Name));
    }

    [Fact]
    public async Task Items_ExposeFullPathAndFolderIdForDrillDown()
    {
        var page = await _search.SearchAsync(new SearchRequest(
            _adminId, true, [C(SearchField.FileName, "summary")], SearchOperator.And, _folderId, null, 1), TestContext.Current.CancellationToken);

        var item = Assert.Single(page.Items);
        Assert.Equal(_folderId, item.SearchFolderId);
        Assert.Equal(P(Root, "reports", "summary.docx"), item.FullPath);
        Assert.Equal(P(Root, "reports"), item.FolderPath);
    }

    [Fact]
    public async Task Paging_UsesResolvedPageSize()
    {
        var users = _scope.ServiceProvider.GetRequiredService<IUserAdminService>();
        await users.SetPageSizeAsync(_adminId, 3, TestContext.Current.CancellationToken);

        SearchPage Page(int p) => _search.SearchAsync(new SearchRequest(_adminId, true, [], SearchOperator.And, _folderId, null, p)).Result;

        var first = Page(1);
        var last = Page(3);
        var beyond = Page(4);

        Assert.Equal(3, first.PageSize);
        Assert.Equal(7, first.TotalCount);
        Assert.Equal(3, first.TotalPages);
        Assert.Equal(3, first.Items.Count);
        Assert.Single(last.Items);
        Assert.Empty(beyond.Items);
        Assert.Equal(1, Page(0).Page);
    }

    [Fact]
    public async Task ResolvePageSize_UserThenDefaultThen500()
    {
        var settings = _scope.ServiceProvider.GetRequiredService<IAdminSettingsService>();
        var users = _scope.ServiceProvider.GetRequiredService<IUserAdminService>();

        Assert.Equal(SystemSetting.DefaultPageSize, await _search.ResolvePageSizeAsync(_memberId, TestContext.Current.CancellationToken));
        await settings.SetDefaultPageSizeAsync(100, TestContext.Current.CancellationToken);
        Assert.Equal(100, await _search.ResolvePageSizeAsync(_memberId, TestContext.Current.CancellationToken));
        await users.SetPageSizeAsync(_memberId, 25, TestContext.Current.CancellationToken);
        Assert.Equal(25, await _search.ResolvePageSizeAsync(_memberId, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DateRange_WithExplicitTimeZone_AppliesUtcBoundaryCorrectly()
    {
        var jst = TimeZoneInfo.CreateCustomTimeZone("JST", TimeSpan.FromHours(9), "JST", "JST");

        // report-2026.xlsx は 2026-01-10 00:00:00 UTC（JST では 2026-01-10 09:00:00 JST）
        // JST の 2026-01-10 を指定するとヒットする
        var hitRequest = new SearchRequest(
            _adminId, true,
            [new SearchCondition { Field = SearchField.ModifiedDate, From = new DateTime(2026, 1, 10), To = new DateTime(2026, 1, 10) }],
            SearchOperator.And, _folderId, null, 1, TimeZone: jst);
        var hitResult = await _search.SearchAsync(hitRequest, TestContext.Current.CancellationToken);
        Assert.Contains(hitResult.Items, i => i.Name == "report-2026.xlsx");

        // JST の 2026-01-11 を指定すると（翌日なので）ヒットしない
        var missRequest = new SearchRequest(
            _adminId, true,
            [new SearchCondition { Field = SearchField.ModifiedDate, From = new DateTime(2026, 1, 11), To = new DateTime(2026, 1, 11) }],
            SearchOperator.And, _folderId, null, 1, TimeZone: jst);
        var missResult = await _search.SearchAsync(missRequest, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(missResult.Items, i => i.Name == "report-2026.xlsx");
    }

    [Fact]
    public async Task All_ThreeCharactersOrMore_UsesUnion_MatchesFilesFts_DirectoriesFts_AndExtension()
    {
        // 1. ファイル名にマッチ（FilesFts 経由）
        var byName = await NamesAsync(_adminId, true, SearchOperator.And, _folderId, null, C(SearchField.All, "secret"));
        Assert.Equal(["secret-report.txt"], byName);

        // 2. フォルダパスにマッチ（DirectoriesFts 経由で配下のファイルがヒット）
        var byFolder = await NamesAsync(_adminId, true, SearchOperator.And, _folderId, null, C(SearchField.All, "reports"));
        Assert.Contains("summary.docx", byFolder);
        Assert.Contains("old", byFolder);

        // 3. 拡張子にマッチ（Extension 経由）
        var byExt = await NamesAsync(_adminId, true, SearchOperator.And, _folderId, null, C(SearchField.All, "xlsx"));
        Assert.Equal(["report-2026.xlsx"], byExt);

        // 4. ファイル名・フォルダ名の両方にヒットし重複排除されるケース
        var byBoth = await NamesAsync(_adminId, true, SearchOperator.And, _folderId, null, C(SearchField.All, "old"));
        // "old" はフォルダ名（DirectoriesFts）で a.txt が配下、かつディレクトリ自身（FilesFts）でもヒット
        Assert.Equal(["a.txt", "old"], byBoth);
    }

    [Fact]
    public async Task All_WithDotPrefix_MatchesExtensionViaUnion()
    {
        // ".txt" は長さ 4 >= 3。ext は "txt" となり、Extension = 'txt' および FilesFts MATCH '".txt"' が UNION される
        var names = await NamesAsync(_adminId, true, SearchOperator.And, _folderId, null, C(SearchField.All, ".txt"));
        Assert.Equal(["a.txt", "memo.txt", "secret-report.txt"], names);
    }

    [Fact]
    public async Task All_DotsOnly_DoesNotMatchAllFilesDueToEmptyExtension()
    {
        // "..." は長さ 3 だが TrimStart('.') で ext が空になるため、Extension への無条件一致が抑止される
        var names = await NamesAsync(_adminId, true, SearchOperator.And, _folderId, null, C(SearchField.All, "..."));
        Assert.Empty(names);
    }

    [Fact]
    public async Task All_LessThanThreeChars_FallsBackToLikeCorrectly()
    {
        // 2文字 "me" は LIKE フォールバックで memo.txt にヒット
        var names = await NamesAsync(_adminId, true, SearchOperator.And, _folderId, null, C(SearchField.All, "me"));
        Assert.Equal(["memo.txt"], names);
    }

    private SearchService CappedService(int countLimit)
    {
        var sp = _scope.ServiceProvider;
        return new SearchService(
            sp.GetRequiredService<AppDbContext>(), sp.GetRequiredService<IFilesDbFactory>(), sp.GetRequiredService<IAdminSettingsService>())
        {
            CountLimit = countLimit,
        };
    }

    [Fact]
    public async Task Count_AboveLimit_IsCappedAndPagingStopsAtLimit()
    {
        var ct = TestContext.Current.CancellationToken;
        var users = _scope.ServiceProvider.GetRequiredService<IUserAdminService>();
        await users.SetPageSizeAsync(_adminId, 3, ct);
        var search = CappedService(5);

        Task<SearchPage> Page(int p) => search.SearchAsync(new SearchRequest(_adminId, true, [], SearchOperator.And, _folderId, null, p), ct);

        var first = await Page(1);
        var second = await Page(2);
        var beyond = await Page(3);

        // 7 件ヒットするが、上限 5 件までしか数えない。
        Assert.True(first.IsTotalCapped);
        Assert.Equal(5, first.TotalCount);
        Assert.Equal(2, first.TotalPages);
        Assert.Equal(3, first.Items.Count);
        Assert.Equal(2, second.Items.Count); // 上限 5 件までなので、最終ページは残りの 2 件だけ。
        Assert.Empty(beyond.Items);
        Assert.True(beyond.IsTotalCapped);
    }

    [Fact]
    public async Task Capped_PageSizeLargerThanTheLimit_ReturnsOnlyTheLimit()
    {
        var ct = TestContext.Current.CancellationToken;
        var users = _scope.ServiceProvider.GetRequiredService<IUserAdminService>();
        await users.SetPageSizeAsync(_adminId, 10, ct);

        var page = await CappedService(5).SearchAsync(
            new SearchRequest(_adminId, true, [], SearchOperator.And, _folderId, null, 1), ct);

        Assert.True(page.IsTotalCapped);
        Assert.Equal(5, page.Items.Count);
    }

    [Fact]
    public async Task Capped_IgnoresRequestedSortAndReturnsStorageOrder()
    {
        var ct = TestContext.Current.CancellationToken;
        var users = _scope.ServiceProvider.GetRequiredService<IUserAdminService>();
        await users.SetPageSizeAsync(_adminId, 3, ct);
        var filesDb = await _seeder.DatabaseAsync(_folderId);
        var byId = await filesDb.Files.AsNoTracking().OrderBy(f => f.Id).Select(f => f.Name).ToListAsync(ct);
        var search = CappedService(5);

        Task<SearchPage> Page(int p) => search.SearchAsync(
            new SearchRequest(_adminId, true, [], SearchOperator.And, _folderId, null, p, SearchSortKey.Name, Descending: true), ct);

        var first = await Page(1);
        var second = await Page(2);

        Assert.True(first.IsUnsorted);
        Assert.Equal(byId.Take(3), first.Items.Select(i => i.Name));
        Assert.Equal(byId.Skip(3).Take(2), second.Items.Select(i => i.Name)); // 上限 5 件まで。
    }

    [Fact]
    public async Task NotCapped_AppliesRequestedSort()
    {
        var page = await CappedService(7).SearchAsync(
            new SearchRequest(_adminId, true, [], SearchOperator.And, _folderId, null, 1, SearchSortKey.Name, Descending: true),
            TestContext.Current.CancellationToken);

        Assert.False(page.IsUnsorted);
        var names = page.Items.Select(i => i.Name).ToList();
        Assert.Equal(names.OrderByDescending(n => n, StringComparer.Ordinal), names);
    }

    [Fact]
    public async Task Count_AtLimit_IsNotCapped()
    {
        var page = await CappedService(7).SearchAsync(
            new SearchRequest(_adminId, true, [], SearchOperator.And, _folderId, null, 1), TestContext.Current.CancellationToken);

        Assert.False(page.IsTotalCapped);
        Assert.Equal(7, page.TotalCount);
    }

    [Fact]
    public async Task Count_DefaultLimit_ComesFromTheAdminSetting()
    {
        // 差し替えがなければ管理者の設定（未設定なら既定値）を使う。
        Assert.Null(((SearchService)_search).CountLimit);
        var page = await _search.SearchAsync(
            new SearchRequest(_adminId, true, [], SearchOperator.And, _folderId, null, 1), TestContext.Current.CancellationToken);

        Assert.False(page.IsTotalCapped);
        Assert.Equal(7, page.TotalCount);
    }

    [Fact]
    public async Task Count_UsesTheConfiguredLimit_AndFollowsChanges()
    {
        var ct = TestContext.Current.CancellationToken;
        var settings = _scope.ServiceProvider.GetRequiredService<IAdminSettingsService>();
        var filesDb = await _seeder.DatabaseAsync(_folderId);
        var directoryId = await filesDb.Directories.Where(d => d.Path == Root)
            .Select(d => d.Id).SingleAsync(ct);
        var now = DateTime.UtcNow;
        filesDb.Files.AddRange(Enumerable.Range(0, SearchLimits.CountLimitMin).Select(i => new FileEntry
        {
            DirectoryId = directoryId, Name = $"bulk{i:D4}.dat", Extension = "dat", Size = 1,
            ModifiedAt = now, CreatedAt = now,
        }));
        await filesDb.SaveChangesAsync(ct);
        var request = new SearchRequest(_adminId, true, [], SearchOperator.And, _folderId, null, 1);

        // 7 + 1,000 件ヒットする。上限 1,000 なら打ち切り・並べ替えなし。
        Assert.True((await settings.SetSearchCountLimitAsync(SearchLimits.CountLimitMin, ct)).Succeeded);
        var capped = await _search.SearchAsync(request, ct);
        Assert.True(capped.IsTotalCapped);
        Assert.True(capped.IsUnsorted);
        Assert.Equal(SearchLimits.CountLimitMin, capped.TotalCount);

        // 上限を上げると、同じ検索が全件数えられて並べ替えられる。
        Assert.True((await settings.SetSearchCountLimitAsync(2_000, ct)).Succeeded);
        var full = await _search.SearchAsync(request, ct);
        Assert.False(full.IsTotalCapped);
        Assert.False(full.IsUnsorted);
        Assert.Equal(SearchLimits.CountLimitMin + 7, full.TotalCount);
    }

    [Fact]
    public async Task FolderFilter_ExcludesSiblingsWithSamePrefix()
    {
        // 初期データと同じ seeder を使う（登録済みフォルダの Id を引き継ぐため）。
        var seeder = _seeder;
        await seeder.AddAsync(_folderId, Root, "reports-old", isDirectory: true);
        await seeder.AddAsync(_folderId, P(Root, "reports-old"), "x.txt", "txt", 1);
        await seeder.AddAsync(_folderId, Root, "reports]", isDirectory: true);
        await seeder.AddAsync(_folderId, P(Root, "reports]"), "y.txt", "txt", 1);
        await seeder.AddAsync(_folderId, Root, "Reports2", isDirectory: true);

        var names = await NamesAsync(_adminId, true, SearchOperator.And, _folderId, P(Root, "reports"));

        // reports 自身（親の中のエントリ）と配下すべて。名前の前方だけ同じフォルダは含まない。
        Assert.Equal(["a.txt", "old", "reports", "summary.docx"], names);
    }

    [Fact]
    public async Task FolderFilter_WithTrailingSeparator_MatchesSameSubtree()
    {
        var names = await NamesAsync(
            _adminId, true, SearchOperator.And, _folderId, P(Root, "reports") + Path.DirectorySeparatorChar);

        // 末尾の区切り文字は無視され、区切り文字なしと同じ結果（フォルダ自身を含む）になる。
        Assert.Equal(["a.txt", "old", "reports", "summary.docx"], names);
    }

    [Fact]
    public async Task FolderFilter_RootFolder_MatchesEverythingInIt()
    {
        var names = await NamesAsync(_adminId, true, SearchOperator.And, _folderId, Root);

        Assert.Equal(7, names.Count);
    }

    [Fact]
    public async Task FolderFilter_UsesRangeComparisonInsteadOfLike()
    {
        var ct = TestContext.Current.CancellationToken;
        var sp = _scope.ServiceProvider;
        var capture = new CommandCapture();
        var search = new SearchService(
            sp.GetRequiredService<AppDbContext>(), _host.CreateFilesFactory(b => b.AddInterceptors(capture)), sp.GetRequiredService<IAdminSettingsService>());

        var page = await search.SearchAsync(
            new SearchRequest(_adminId, true, [], SearchOperator.And, _folderId, P(Root, "reports"), 1), ct);
        await search.GetSubFoldersAsync(_adminId, true, _folderId, P(Root, "reports"), ct);

        Assert.Equal(4, page.TotalCount);
        Assert.NotEmpty(capture.Commands);
        Assert.DoesNotContain(capture.Commands, c => c.Contains("LIKE", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(capture.Commands, c => c.Contains(">=", StringComparison.Ordinal));
        Assert.Contains(capture.Commands, c => c.Contains("UNION ALL", StringComparison.Ordinal));
    }

    /// <summary>フォルダの DB に発行した SQL を記録する検索サービス（フォルダごとの DB は、検索のたびに開いて閉じる）。</summary>
    private (SearchService Search, CommandCapture Capture) CapturingService(int countLimit)
    {
        var sp = _scope.ServiceProvider;
        var capture = new CommandCapture();
        var search = new SearchService(
            sp.GetRequiredService<AppDbContext>(), _host.CreateFilesFactory(b => b.AddInterceptors(capture)), sp.GetRequiredService<IAdminSettingsService>())
        {
            CountLimit = countLimit,
        };
        return (search, capture);
    }

    private async Task<List<string>> NamesInIdOrderAsync(params string[] names)
    {
        var filesDb = await _seeder.DatabaseAsync(_folderId);
        return await filesDb.Files.AsNoTracking().Where(f => names.Contains(f.Name)).OrderBy(f => f.Id).Select(f => f.Name)
            .ToListAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task FtsDriver_FileNameAndOtherCondition_ReturnsIntersectionWithinPermissions()
    {
        var conditions = new[] { C(SearchField.FileName, "rep"), C(SearchField.Extension, "txt") };

        Assert.Equal(["secret-report.txt"], await NamesAsync(_adminId, true, SearchOperator.And, _folderId, null, conditions));
        Assert.Equal(["secret-report.txt"], await NamesAsync(_memberId, false, SearchOperator.And, _folderId, null, conditions));
        Assert.Empty(await NamesAsync(_memberId, false, SearchOperator.And, _otherFolderId, null, conditions));
        Assert.Equal(["reports"], await NamesAsync(
            _adminId, true, SearchOperator.And, _folderId, Root, C(SearchField.FileName, "rep"), C(SearchField.FileName, "ts")));
    }

    [Theory]
    [InlineData(SearchField.FileName, "rep", new[] { "report-2026.xlsx", "reports", "secret-report.txt" })]
    [InlineData(SearchField.All, "txt", new[] { "memo.txt", "a.txt", "secret-report.txt" })]
    public async Task FtsDriver_Capped_ReturnsStorageOrderAcrossPages(SearchField field, string text, string[] expected)
    {
        var ct = TestContext.Current.CancellationToken;
        var users = _scope.ServiceProvider.GetRequiredService<IUserAdminService>();
        await users.SetPageSizeAsync(_adminId, 1, ct);
        var (search, _) = CapturingService(countLimit: 2);

        var names = new List<string>();
        for (var p = 1; p <= 2; p++)
        {
            var page = await search.SearchAsync(
                new SearchRequest(_adminId, true, [C(field, text)], SearchOperator.And, _folderId, null, p, SearchSortKey.Name, Descending: true), ct);
            Assert.True(page.IsUnsorted);
            names.AddRange(page.Items.Select(i => i.Name));
        }

        // 上限 2 件まで（Id 順の先頭 2 件）。指定した並べ替え（名前の降順）は使わない。
        Assert.Equal((await NamesInIdOrderAsync(expected)).Take(2), names);
    }

    [Fact]
    public async Task FtsDriver_GeneratedSql_StartsFromFtsWithoutInListOrCast()
    {
        var ct = TestContext.Current.CancellationToken;
        var (search, capture) = CapturingService(countLimit: 1);

        foreach (var field in new[] { SearchField.FileName, SearchField.All })
        {
            capture.Commands.Clear();
            var page = await search.SearchAsync(
                new SearchRequest(_adminId, true, [C(field, "report")], SearchOperator.And, _folderId, null, 1), ct);
            Assert.True(page.IsUnsorted);

            var fts = capture.Commands.Where(c => c.Contains("FilesFts", StringComparison.Ordinal)).ToList();
            Assert.Equal(2, fts.Count); // 件数とページ
            Assert.All(fts, sql =>
            {
                Assert.Contains("LIMIT 9223372036854775807", sql);
                Assert.DoesNotContain("CAST(", sql);
                Assert.DoesNotContain("\"Id\" IN (", sql);
            });
        }
    }

    [Fact]
    public async Task UnionDriver_UsedForOrOfFtsAndExtensionConditions()
    {
        var ct = TestContext.Current.CancellationToken;
        var (search, capture) = CapturingService(countLimit: 100);

        var page = await search.SearchAsync(new SearchRequest(
            _adminId, true, [C(SearchField.FileName, "rep"), C(SearchField.Extension, "docx, .TXT")], SearchOperator.Or, _folderId, null, 1), ct);

        Assert.Equal(
            ["a.txt", "memo.txt", "report-2026.xlsx", "reports", "secret-report.txt", "summary.docx"],
            page.Items.Select(i => i.Name).Order().ToList());
        var driven = capture.Commands.Where(c => c.Contains("LIMIT 9223372036854775807", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, driven.Count); // 件数とページ
        Assert.All(driven, sql => Assert.Contains("UNION", sql));
    }

    [Theory]
    [InlineData(SearchField.ModifiedDate)]
    [InlineData(SearchField.FolderName)]
    [InlineData(SearchField.FileName)] // 3 文字未満（LIKE）は Id 順に流せない
    public async Task UnionDriver_NotUsedWhenAnyOrConditionCannotStream(SearchField other)
    {
        var ct = TestContext.Current.CancellationToken;
        var (search, capture) = CapturingService(countLimit: 100);
        var condition = other switch
        {
            SearchField.ModifiedDate => C(other, from: new DateTime(2026, 3, 1), to: new DateTime(2026, 3, 1)),
            SearchField.FolderName => C(other, "old"),
            _ => C(other, "me"),
        };

        var page = await search.SearchAsync(new SearchRequest(
            _adminId, true, [C(SearchField.FileName, "summary"), condition], SearchOperator.Or, _folderId, null, 1), ct);

        var expected = other == SearchField.FolderName ? new[] { "a.txt", "summary.docx" } : ["memo.txt", "summary.docx"];
        Assert.Equal(expected, page.Items.Select(i => i.Name).Order());
        Assert.DoesNotContain(capture.Commands, c => c.Contains("LIMIT 9223372036854775807", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnionDriver_ExtensionDotMatchesEntriesWithoutExtension()
    {
        var names = await NamesAsync(
            _adminId, true, SearchOperator.Or, _folderId, null, C(SearchField.FileName, "memo"), C(SearchField.Extension, "."));

        // "." は拡張子のないエントリ（ここではフォルダ）に一致する。AND/OR の式で判定したときと同じ。
        Assert.Equal(["memo.txt", "old", "reports"], names);
    }

    [Fact]
    public async Task UnionDriver_RespectsPermissionsAndFolderScope()
    {
        SearchCondition[] conditions = [C(SearchField.FileName, "report"), C(SearchField.Extension, "txt")];

        Assert.Equal(
            ["a.txt", "memo.txt", "report-2026.xlsx", "reports", "secret-report.txt"],
            await NamesAsync(_memberId, false, SearchOperator.Or, _folderId, null, conditions));
        Assert.Empty(await NamesAsync(_memberId, false, SearchOperator.Or, _otherFolderId, null, conditions));
        Assert.Equal(["a.txt"], await NamesAsync(_adminId, true, SearchOperator.Or, _folderId, P(Root, "reports", "old"), conditions));
    }

    [Fact]
    public async Task Owner_PartialMatch_LooksUpOwnersBeforeFiles()
    {
        var ct = TestContext.Current.CancellationToken;
        var (search, capture) = CapturingService(countLimit: 100);

        var page = await search.SearchAsync(
            new SearchRequest(_adminId, true, [C(SearchField.Owner, "LIC")], SearchOperator.And, _folderId, null, 1), ct);

        // オーナーのない（null）エントリは一致しない。名前は Owners 表で絞ってから OwnerId で引く（Files と結合しない）。
        Assert.Equal(["report-2026.xlsx", "summary.docx"], page.Items.Select(i => i.Name).Order());
        var count = capture.Commands.First(c => c.Contains("COUNT(*)", StringComparison.Ordinal));
        Assert.Contains("\"OwnerId\" IN (", count);
        Assert.DoesNotContain("JOIN", count);
        Assert.Empty(await NamesAsync(_adminId, true, SearchOperator.And, _folderId, null, C(SearchField.Owner, "%")));
    }

    [Fact]
    public async Task FolderName_ShortTerm_MatchesThroughDirectoriesWithoutJoin()
    {
        var ct = TestContext.Current.CancellationToken;
        var (search, capture) = CapturingService(countLimit: 100);

        foreach (var field in new[] { SearchField.FolderName, SearchField.All })
        {
            capture.Commands.Clear();
            var page = await search.SearchAsync(
                new SearchRequest(_adminId, true, [C(field, "ld")], SearchOperator.And, _folderId, null, 1), ct);

            // フォルダパスに "ld" を含むエントリ（一時フォルダのパスに含まれても成り立つよう、期待値もパスから求める）。
            var rows = await (await _seeder.DatabaseAsync(_folderId)).Rows().ToListAsync(ct);
            var expected = rows
                .Where(r => r.FolderPath.Contains("ld", StringComparison.OrdinalIgnoreCase)
                    || (field == SearchField.All && r.Name.Contains("ld", StringComparison.OrdinalIgnoreCase)))
                .Select(r => r.Name).Order().ToList();
            Assert.Contains("a.txt", expected);
            Assert.Equal(expected, page.Items.Select(i => i.Name).Order().ToList());
            var count = capture.Commands.First(c => c.Contains("COUNT(*)", StringComparison.Ordinal));
            Assert.Contains("\"DirectoryId\" IN (", count);
            Assert.DoesNotContain("JOIN", count);
        }
    }

    [Fact]
    public async Task FolderName_Capped_ReturnsEntriesInFolderOrder()
    {
        var ct = TestContext.Current.CancellationToken;
        var users = _scope.ServiceProvider.GetRequiredService<IUserAdminService>();
        await users.SetPageSizeAsync(_adminId, 1, ct);
        var search = CappedService(2);
        var filesDb = await _seeder.DatabaseAsync(_folderId);
        var inFolderOrder = await filesDb.Files.AsNoTracking()
            .Where(f => f.Directory!.Path.Contains("reports"))
            .OrderBy(f => f.DirectoryId).ThenBy(f => f.Name)
            .Select(f => f.Name)
            .ToListAsync(ct);

        var names = new List<string>();
        for (var p = 1; p <= 2; p++)
        {
            var page = await search.SearchAsync(
                new SearchRequest(_adminId, true, [C(SearchField.FolderName, "reports")], SearchOperator.And, _folderId, null, p), ct);
            Assert.True(page.IsUnsorted);
            names.AddRange(page.Items.Select(i => i.Name));
        }

        // 上限 2 件まで、フォルダ（DirectoryId）・名前の順。
        Assert.Equal(3, inFolderOrder.Count);
        Assert.Equal(inFolderOrder.Take(2), names);
    }

    [Fact]
    public async Task NotCapped_SortedPage_JoinsOnlyMatchingIds()
    {
        var ct = TestContext.Current.CancellationToken;
        var (search, capture) = CapturingService(countLimit: 100);

        var page = await search.SearchAsync(new SearchRequest(
            _adminId, true, [C(SearchField.Extension, "txt")], SearchOperator.And, _folderId, null, 1, SearchSortKey.Size, Descending: true), ct);

        Assert.False(page.IsUnsorted);
        Assert.Equal(["secret-report.txt", "memo.txt", "a.txt"], page.Items.Select(i => i.Name));
        var pageSql = capture.Commands.Single(c => c.Contains("ORDER BY", StringComparison.Ordinal));
        Assert.Contains("\"Id\" IN (", pageSql);
    }

    [Fact]
    public async Task FtsDriver_ExportAndSortedSearch_UseRequestedOrder()
    {
        var ct = TestContext.Current.CancellationToken;
        var request = new SearchRequest(
            _adminId, true, [C(SearchField.FileName, "rep")], SearchOperator.And, _folderId, null, 1, SearchSortKey.Name, Descending: true);

        var page = await _search.SearchAsync(request, ct);
        var exported = new List<string>();
        await foreach (var item in _search.ExportAsync(request, 100, ct))
        {
            exported.Add(item.Name);
        }

        string[] expected = ["secret-report.txt", "reports", "report-2026.xlsx"];
        Assert.False(page.IsUnsorted);
        Assert.Equal(expected, page.Items.Select(i => i.Name));
        Assert.Equal(expected, exported);
    }

    private sealed class CommandCapture : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override ValueTask<System.Data.Common.DbDataReader> ReaderExecutedAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandExecutedEventData eventData,
            System.Data.Common.DbDataReader result, CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<object?> ScalarExecutedAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandExecutedEventData eventData,
            object? result, CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }
}
