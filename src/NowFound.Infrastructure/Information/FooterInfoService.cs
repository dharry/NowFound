using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using NowFound.Application.Information;
using NowFound.Infrastructure.Data;

namespace NowFound.Infrastructure.Information;

/// <summary>
/// フッター用の情報。ファイル情報の最終更新は、検索対象フォルダごとの DB（IndexState）の最新の走査時刻（MAX）で求め、
/// 全ページ分の問い合わせを避けるため短くキャッシュする。
/// </summary>
public sealed class FooterInfoService(IFilesDbFactory files, IMemoryCache cache) : IFooterInfoService
{
    internal const string CacheKey = "footer-files-updated";

    internal static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(30);

    public async Task<FooterInfo> GetAsync(CancellationToken ct = default)
    {
        var updated = await cache.GetOrCreateAsync(CacheKey, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = CacheDuration;
            return await LatestScanAsync(ct);
        });

        return new FooterInfo(Environment.MachineName, updated);
    }

    private async Task<DateTime?> LatestScanAsync(CancellationToken ct)
    {
        DateTime? latest = null;
        foreach (var id in files.ExistingFolderIds())
        {
            using var db = files.OpenForRead(id);
            if (db is null)
            {
                continue;
            }

            var scanned = await db.IndexStates.AsNoTracking().MaxAsync(s => (DateTime?)s.LastScanUtc, ct);
            if (scanned is { } value && (latest is null || value > latest))
            {
                latest = value;
            }
        }

        return latest;
    }
}
