using System.Reflection;

namespace NowFound.Web;

/// <summary>製品の情報。バージョンはビルド時に リポジトリ直下の VERSION から埋め込まれる（csproj の InformationalVersion）。</summary>
public static class ProductInfo
{
    /// <summary>製作者の名前（フッターに表示する）。</summary>
    public const string Author = "Akifumi Kishi";

    private static readonly Lazy<string> VersionValue = new(ReadVersion);

    /// <summary>製品バージョン（例: 1.3.0）。埋め込みがない場合は <c>unknown</c>。</summary>
    public static string Version => VersionValue.Value;

    private static string ReadVersion()
    {
        var informational = typeof(ProductInfo).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;

        // SourceLink などが付ける "+commit" 以降は表示しない。
        var version = informational?.Split('+', 2)[0].Trim();
        return string.IsNullOrEmpty(version) ? "unknown" : version;
    }
}
