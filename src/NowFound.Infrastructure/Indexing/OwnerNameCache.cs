using System.Collections.Concurrent;

namespace NowFound.Infrastructure.Indexing;

/// <summary>
/// SID（文字列表現）からアカウント名（DOMAIN\user）への変換結果をキャッシュする。
/// SID の変換はドメインコントローラーへの問い合わせを伴い、数百万ファイルで 1 件ずつ行うと走査の大半を占めるため、
/// 同じ SID は 1 回の実行中に 1 度だけ変換する。オーナーになるアカウントは多くても数千程度なので、キャッシュは小さい。
/// </summary>
/// <remarks>
/// 変換できない SID（削除済みアカウントなど）は <paramref name="translate"/> が null を返し、その結果もキャッシュする。
/// 例外（ドメインコントローラーに接続できないなど）はキャッシュせずに呼び出し元へ伝え、次のファイルで再試行させる。
/// 並列走査から呼ばれても安全（スレッドセーフ）。
/// </remarks>
public sealed class OwnerNameCache(Func<string, string?> translate)
{
    private readonly ConcurrentDictionary<string, string?> _names = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>キャッシュしている SID の数。</summary>
    public int Count => _names.Count;

    public string? Resolve(string sid) => _names.GetOrAdd(sid, translate);
}
