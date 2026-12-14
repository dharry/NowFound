namespace NowFound.IntegrationTests;

/// <summary>
/// クラス内のテストで 1 つのホスト（<see cref="WebAppFactory"/>）を共有するためのフィクスチャ。
/// 初期管理者の初回ログイン（パスワード変更の強制）は起動時に 1 回だけ済ませる。
/// 共有するので、テストは DB の状態を書き換えても他のテストに影響しないように書くこと。
/// </summary>
public sealed class SharedAdminAppFixture : IAsyncLifetime
{
    public const string AdminEmail = "admin@nowfound.invalid";
    public const string AdminPassword = "NewPassw0rd!";

    public WebAppFactory Factory { get; } = new();

    public async ValueTask InitializeAsync()
    {
        using var client = Factory.CreateBrowserLikeClient();
        await client.LoginAsAdminAsync();
    }

    public ValueTask DisposeAsync()
    {
        Factory.Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>パスワード変更済みの管理者でログインしたクライアントを返す。</summary>
    public async Task<HttpClient> CreateAdminClientAsync()
    {
        var client = Factory.CreateBrowserLikeClient();
        await client.LoginAsync(AdminEmail, AdminPassword);
        return client;
    }
}
