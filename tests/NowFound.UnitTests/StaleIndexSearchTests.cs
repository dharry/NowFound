using Microsoft.Extensions.DependencyInjection;
using NowFound.Application.Indexing;
using NowFound.Application.Search;
using NowFound.Application.Settings;
using NowFound.Domain.Entities;
using NowFound.Infrastructure.Data;
using NowFound.Infrastructure.Indexing;

namespace NowFound.UnitTests;

/// <summary>フォルダのパスや除外条件を変えた後、再収集に成功するまで、旧設定の索引を検索・ツリー・出力に使わない。</summary>
public sealed class StaleIndexSearchTests : IAsyncLifetime
{
    private TestHost _host = null!;
    private IServiceScope _scope = null!;
    private IAdminSettingsService _settings = null!;
    private ISearchService _search = null!;
    private FilesSeeder _seeder = null!;
    private string _adminId = null!;
    private string _oldRoot = null!;
    private string _newRoot = null!;
    private int _folderId;

    public async ValueTask InitializeAsync()
    {
        _host = await TestHost.CreateAsync();
        _scope = _host.Services.CreateScope();
        var sp = _scope.ServiceProvider;
        _search = sp.GetRequiredService<ISearchService>();
        _settings = sp.GetRequiredService<IAdminSettingsService>();
        _adminId = (await sp.GetRequiredService<NowFound.Application.Users.IUserAdminService>().ListAsync()).Single(u => u.IsAdmin).Id;

        var baseDir = Path.Combine(Path.GetTempPath(), "mk-stale-" + Guid.NewGuid().ToString("N"));
        _oldRoot = Path.Combine(baseDir, "old");
        _newRoot = Path.Combine(baseDir, "new");
        Directory.CreateDirectory(Path.Combine(_oldRoot, "sub"));
        Directory.CreateDirectory(Path.Combine(_newRoot, "sub"));
        await File.WriteAllTextAsync(Path.Combine(_oldRoot, "old-report.txt"), "x");
        await File.WriteAllTextAsync(Path.Combine(_newRoot, "new-report.txt"), "x");

        await _settings.SaveFolderAsync(new FolderEdit { Name = "F", Path = _oldRoot });
        _folderId = (await _settings.ListFoldersAsync()).Single().Id;
        _seeder = new FilesSeeder(_host.FilesFactory);
        await IndexAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _seeder.DisposeAsync();
        _scope.Dispose();
        await _host.DisposeAsync();
        var baseDir = Path.GetDirectoryName(_oldRoot)!;
        if (Directory.Exists(baseDir))
        {
            Directory.Delete(baseDir, true);
        }
    }

    /// <summary>Indexer と同じく、現在のフォルダ定義で収集する。</summary>
    private async Task IndexAsync()
    {
        var target = (await IndexSynchronizer.LoadTargetsAsync(_scope.ServiceProvider.GetRequiredService<AppDbContext>())).Single();
        var db = await _seeder.DatabaseAsync(_folderId);
        await new IndexSynchronizer(new FileScanner()).SyncAsync(db, target);
    }

    private SearchRequest Request(int? folderId) =>
        new(_adminId, true, [new SearchCondition { Field = SearchField.FileName, Text = "report" }],
            SearchOperator.And, folderId, null, 1, SearchSortKey.Path, false);

    private async Task SetPathAsync(string path) =>
        await _settings.SaveFolderAsync(new FolderEdit { Id = _folderId, Name = "F", Path = path });

    private async Task<bool> NothingFromOldIndexAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var single = await _search.SearchAsync(Request(_folderId), ct);
        await _settings.SetCrossFolderSearchAsync(true, ct);
        var cross = await _search.SearchAsync(Request(null), ct);
        var tree = await _search.GetSubFoldersAsync(_adminId, true, _folderId, null, ct);
        var exported = new List<SearchResultItem>();
        await foreach (var item in _search.ExportAsync(Request(_folderId), 100, ct))
        {
            exported.Add(item);
        }

        return single.Items.Count == 0 && single.NotIndexed
            && cross.Items.Count == 0 && cross.NotIndexedFolders?.Count == 1
            && tree.Count == 0 && exported.Count == 0;
    }

    [Fact]
    public async Task BeforeChange_TheIndexIsSearchable()
    {
        var page = await _search.SearchAsync(Request(_folderId), TestContext.Current.CancellationToken);

        Assert.Single(page.Items);
        Assert.False(page.NotIndexed);
        Assert.Single(await _search.GetSubFoldersAsync(_adminId, true, _folderId, null, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AfterPathChange_BeforeReindex_OldIndexIsNotUsed()
    {
        await SetPathAsync(_newRoot);

        Assert.True(await NothingFromOldIndexAsync());
    }

    [Fact]
    public async Task AfterPathChange_WhenNewRootIsUnreachable_OldIndexStaysHidden()
    {
        await SetPathAsync(Path.Combine(_newRoot, "missing"));
        await IndexAsync(); // ルートがないので何もしない（収集状態は更新されない）

        Assert.True(await NothingFromOldIndexAsync());
    }

    [Fact]
    public async Task AfterPathChange_AndReindex_NewIndexIsUsed()
    {
        await SetPathAsync(_newRoot);
        await IndexAsync();

        var page = await _search.SearchAsync(Request(_folderId), TestContext.Current.CancellationToken);

        Assert.False(page.NotIndexed);
        Assert.Equal("new-report.txt", Assert.Single(page.Items).Name);
    }

    [Fact]
    public async Task ChangingExcludeSettings_HidesTheIndexUntilReindexed()
    {
        await _settings.SaveFolderAsync(
            new FolderEdit { Id = _folderId, Name = "F", Path = _oldRoot, ExcludePatterns = ["*.log"] }, TestContext.Current.CancellationToken);

        Assert.True(await NothingFromOldIndexAsync());
        await IndexAsync();
        Assert.Single((await _search.SearchAsync(Request(_folderId), TestContext.Current.CancellationToken)).Items);
    }

    [Fact]
    public async Task RenamingTheFolder_DoesNotHideTheIndex()
    {
        await _settings.SaveFolderAsync(new FolderEdit { Id = _folderId, Name = "Renamed", Path = _oldRoot }, TestContext.Current.CancellationToken);

        Assert.Single((await _search.SearchAsync(Request(_folderId), TestContext.Current.CancellationToken)).Items);
    }
}
