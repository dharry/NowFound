using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using NowFound.Application.Settings;

namespace NowFound.IntegrationTests;

/// <summary>
/// 検索条件入力中のフォルダ絞り込み変更・解除時に、入力値が保持されることの検証。
/// </summary>
public sealed class FolderSearchRetentionTests : IDisposable
{
    private readonly WebAppFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task FolderLinks_RetainConditions_InHrefAndDataAttributes()
    {
        var admin = _factory.CreateBrowserLikeClient();
        await admin.LoginAsAdminAsync();

        var rootA = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "NowFoundTestA_" + Guid.NewGuid()));
        var rootB = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "NowFoundTestB_" + Guid.NewGuid()));
        Directory.CreateDirectory(rootA);
        Directory.CreateDirectory(rootB);

        try
        {
            await admin.PostFormAsync("/Folders/Save", "/Folders/Create",
            [
                new("Name", "FolderA"),
                new("Path", rootA),
            ]);
            await admin.PostFormAsync("/Folders/Save", "/Folders/Create",
            [
                new("Name", "FolderB"),
                new("Path", rootB),
            ]);

            using var scope = _factory.Services.CreateScope();
            var settings = scope.ServiceProvider.GetRequiredService<IAdminSettingsService>();
            var folders = await settings.ListFoldersAsync(TestContext.Current.CancellationToken);
            var folderA = folders.Single(f => f.Name == "FolderA");
            var folderB = folders.Single(f => f.Name == "FolderB");

            // FolderA で絞り込んだ状態で、キーワード "sample-keyword" を指定して検索画面を開く
            var html = await admin.GetStringAsync(
                $"/?FolderId={folderA.Id}&Conditions[0].Field=FileName&Conditions[0].Text=sample-keyword",
                TestContext.Current.CancellationToken);

            // 1. 検索入力ボックスにキーワードが保持されていること
            Assert.Contains("value=\"sample-keyword\"", html);

            // 2. 絞り込み解除（フォルダ一覧に戻る）のリンクは、条件を持ち越さない通常のリンク（フォルダを選び直す）。
            Assert.Contains("data-clear-folder=\"true\"", html);
            Assert.Matches(@"<a href=""/""[^>]*data-clear-folder=""true"">", html);
            Assert.DoesNotMatch(@"href=""/[^""]*sample-keyword[^""]*""[^>]*data-clear-folder=""true""", html);

            // 3. フォルダを選んでいるので、検索欄は使える。
            Assert.DoesNotContain("<fieldset class=\"searchbar-controls\" disabled", html);

            // 4. FolderB のリンクに data-folder-id が付与され、href にキーワードおよび FolderId が保持されていること
            Assert.Contains($"data-folder-id=\"{folderB.Id}\"", html);
            Assert.Matches($@"href=""/[^""]*Conditions(%5B|\[)0(%5D|\])\.Text=sample-keyword[^""]*""[^>]*data-folder-id=""{folderB.Id}""", html);
        }
        finally
        {
            if (Directory.Exists(rootA)) Directory.Delete(rootA, true);
            if (Directory.Exists(rootB)) Directory.Delete(rootB, true);
        }
    }

    [Fact]
    public async Task FolderChange_ViaQuery_PreservesConditionInput()
    {
        var admin = _factory.CreateBrowserLikeClient();
        await admin.LoginAsAdminAsync();

        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "NowFoundTest_" + Guid.NewGuid()));
        Directory.CreateDirectory(root);

        try
        {
            await admin.PostFormAsync("/Folders/Save", "/Folders/Create",
            [
                new("Name", "TargetFolder"),
                new("Path", root),
            ]);

            using var scope = _factory.Services.CreateScope();
            var settings = scope.ServiceProvider.GetRequiredService<IAdminSettingsService>();
            var folder = (await settings.ListFoldersAsync(TestContext.Current.CancellationToken)).Single(f => f.Name == "TargetFolder");

            // フォルダ絞り込み変更時（フォーム送信）を模したリクエスト:
            // FolderId を TargetFolder に変更しつつ、入力値 "mykeyword" を送信
            var html = await admin.GetStringAsync(
                $"/?FolderId={folder.Id}&Conditions[0].Field=FileName&Conditions[0].Text=mykeyword",
                TestContext.Current.CancellationToken);

            // 検索入力欄にキーワードが保持されていること
            Assert.Contains("value=\"mykeyword\"", html);

            // 絞り込みスコープ表示にフォルダ名が出ていること
            Assert.Contains("<strong>TargetFolder</strong>", html);

            // TargetFolder のリンクが current クラスになっていること
            Assert.Contains($"class=\"current\">TargetFolder</a>", html);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task WithoutAFolder_TheSearchBarIsDisabled_AndTheFolderLinksCarryTheConditions()
    {
        var admin = _factory.CreateBrowserLikeClient();
        await admin.LoginAsAdminAsync();
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "NowFoundTestC_" + Guid.NewGuid()));
        Directory.CreateDirectory(root);
        try
        {
            await admin.PostFormAsync("/Folders/Save", "/Folders/Create", [new("Name", "OnlyFolder"), new("Path", root)]);

            // 検索対象フォルダを指定せずに、条件だけを送った（保存した検索を開いた場合や、URL の直接指定）。
            var html = await admin.GetStringAsync(
                "/?FolderId=&FolderPath=&Conditions[0].Field=FileName&Conditions[0].Text=keepme",
                TestContext.Current.CancellationToken);

            // 入力欄は無効（検索ボタン・条件行・詳細欄とも）。値は表示したまま。
            Assert.Equal(2, Regex.Matches(html, "<fieldset class=\"searchbar-controls\" disabled").Count);
            Assert.Contains("value=\"keepme\"", html);
            Assert.Contains("id=\"searchbar-hint\"", html);
            Assert.Contains("検索するフォルダを選んでください", html);

            // 検索は実行せず、フォルダ一覧を出す。絞り込みの表示は出ない。
            Assert.Contains("folder-overview", html);
            Assert.DoesNotContain("<p class=\"scope\">", html);

            // 「フォルダ一覧に戻る」が current。フォルダのリンクは、条件を持ち越して、選ぶとそのフォルダを検索する。
            Assert.Matches(@"<a href=""/"" class=""current"" data-clear-folder=""true"">", html);
            Assert.Matches(@"href=""/[^""]*FolderId=\d+[^""]*""", html);
            Assert.Matches(@"<a[^>]*href=""/[^""]*Conditions(%5B|\[)0(%5D|\])\.Text=keepme[^""]*""[^>]*data-folder-id=""", html);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task TheInitialPage_HasTheSearchBarDisabled_AndNoSearchWasRun()
    {
        var admin = _factory.CreateBrowserLikeClient();
        await admin.LoginAsAdminAsync();

        var html = await admin.GetStringAsync("/", TestContext.Current.CancellationToken);

        Assert.Equal(2, Regex.Matches(html, "<fieldset class=\"searchbar-controls\" disabled").Count);
        Assert.Contains("folder-overview", html);
        Assert.Matches("id=\"save-open\"[^>]*disabled", html);
        Assert.Contains("id=\"tree-toggle\"", html); // 側のパネルの開閉は、フォルダを選ぶ前でも使える。
    }

    [Fact]
    public async Task ChoosingAFolder_EnablesTheSearchBar_AndRemovesTheHint()
    {
        var admin = _factory.CreateBrowserLikeClient();
        await admin.LoginAsAdminAsync();
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "NowFoundTestD_" + Guid.NewGuid()));
        Directory.CreateDirectory(root);
        try
        {
            await admin.PostFormAsync("/Folders/Save", "/Folders/Create", [new("Name", "Chosen"), new("Path", root)]);

            var html = await admin.GetStringAsync("/?FolderId=1", TestContext.Current.CancellationToken);

            Assert.DoesNotContain("<fieldset class=\"searchbar-controls\" disabled", html);
            Assert.DoesNotContain("id=\"searchbar-hint\"", html);
            Assert.DoesNotMatch("id=\"save-open\"[^>]*disabled", html);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task AFolderThatWasNeverCollected_ShowsTheNotCollectedNotice()
    {
        var admin = _factory.CreateBrowserLikeClient();
        await admin.LoginAsAdminAsync();
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "NowFoundTestE_" + Guid.NewGuid()));
        Directory.CreateDirectory(root);
        try
        {
            await admin.PostFormAsync("/Folders/Save", "/Folders/Create", [new("Name", "Pending"), new("Path", root)]);

            var html = await admin.GetStringAsync("/?FolderId=1&Conditions[0].Field=FileName&Conditions[0].Text=abc", TestContext.Current.CancellationToken);

            Assert.Contains("id=\"not-indexed\"", html);
            Assert.Contains("まだ収集されていません", html);
            Assert.DoesNotContain("<table", html);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
