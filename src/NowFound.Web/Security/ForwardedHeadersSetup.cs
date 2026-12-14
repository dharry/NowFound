using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;

namespace NowFound.Web.Security;

/// <summary>リバースプロキシの設定（<c>ForwardedHeaders:KnownProxies</c> / <c>KnownNetworks</c>）を検証して、転送ヘッダーの処理に反映する。</summary>
public static class ForwardedHeadersSetup
{
    public const string ProxiesKey = "ForwardedHeaders:KnownProxies";
    public const string NetworksKey = "ForwardedHeaders:KnownNetworks";

    /// <summary>
    /// 設定値をすべて検証してから反映する。有効な信頼先が 1 つもなければ、転送ヘッダーは処理しない。
    /// 空白だけの値は無視し、解析できない値が 1 つでもあれば（設定箇所を示して）起動を失敗させる。
    /// 信頼先の一覧が空のまま転送ヘッダーを有効にすると、任意の接続元の X-Forwarded-* を信頼してしまうため。
    /// </summary>
    /// <exception cref="InvalidOperationException">解析できない値がある。</exception>
    public static void Apply(ForwardedHeadersOptions options, IEnumerable<string?>? knownProxies, IEnumerable<string?>? knownNetworks)
    {
        var proxies = new List<IPAddress>();
        var networks = new List<System.Net.IPNetwork>();

        foreach (var (value, index) in Normalize(knownProxies))
        {
            proxies.Add(IPAddress.TryParse(value, out var ip)
                ? ip
                : throw Invalid(ProxiesKey, index, value, "an IP address"));
        }

        foreach (var (value, index) in Normalize(knownNetworks))
        {
            networks.Add(System.Net.IPNetwork.TryParse(value, out var network)
                ? network
                : throw Invalid(NetworksKey, index, value, "a network in CIDR notation such as 10.0.0.0/8"));
        }

        if (proxies.Count == 0 && networks.Count == 0)
        {
            // 信頼するプロキシまたはネットワークが明示されていない場合は、転送ヘッダーを無効化する。
            options.ForwardedHeaders = ForwardedHeaders.None;
            return;
        }

        options.ForwardedHeaders = ForwardedHeaders.All;
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
        proxies.ForEach(options.KnownProxies.Add);
        networks.ForEach(options.KnownIPNetworks.Add);
    }

    private static IEnumerable<(string Value, int Index)> Normalize(IEnumerable<string?>? values) =>
        (values ?? []).Select((v, i) => (Value: v?.Trim() ?? string.Empty, Index: i)).Where(x => x.Value.Length > 0);

    private static InvalidOperationException Invalid(string key, int index, string value, string expected) =>
        new($"Invalid configuration '{key}:{index}': '{value}' is not {expected}. Fix or remove it; forwarded headers are not trusted until every value is valid.");
}
