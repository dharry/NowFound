using NowFound.Infrastructure.Indexing;

namespace NowFound.UnitTests;

public sealed class OwnerNameCacheTests
{
    private const string SidA = "S-1-5-21-1000-2000-3000-1001";
    private const string SidB = "S-1-5-21-1000-2000-3000-1002";

    [Fact]
    public void Resolve_SameSid_TranslatesOnlyOnce()
    {
        var calls = 0;
        var cache = new OwnerNameCache(sid => { calls++; return "DOMAIN\\alice"; });

        Assert.Equal("DOMAIN\\alice", cache.Resolve(SidA));
        Assert.Equal("DOMAIN\\alice", cache.Resolve(SidA));
        Assert.Equal("DOMAIN\\alice", cache.Resolve(SidA.ToLowerInvariant()));

        Assert.Equal(1, calls);
        Assert.Equal(1, cache.Count);
    }

    [Fact]
    public void Resolve_DifferentSids_TranslatesEach()
    {
        var calls = new List<string>();
        var cache = new OwnerNameCache(sid => { calls.Add(sid); return sid == SidA ? "DOMAIN\\alice" : "DOMAIN\\bob"; });

        Assert.Equal("DOMAIN\\alice", cache.Resolve(SidA));
        Assert.Equal("DOMAIN\\bob", cache.Resolve(SidB));
        Assert.Equal("DOMAIN\\alice", cache.Resolve(SidA));

        Assert.Equal([SidA, SidB], calls);
    }

    [Fact]
    public void Resolve_UnmappedSid_CachesNull()
    {
        var calls = 0;
        var cache = new OwnerNameCache(_ => { calls++; return null; });

        Assert.Null(cache.Resolve(SidA));
        Assert.Null(cache.Resolve(SidA));

        Assert.Equal(1, calls);
    }

    [Fact]
    public void Resolve_WhenTranslateThrows_DoesNotCacheAndRetries()
    {
        var calls = 0;
        var cache = new OwnerNameCache(_ =>
        {
            calls++;
            return calls == 1 ? throw new SystemException("domain controller unreachable") : "DOMAIN\\alice";
        });

        Assert.Throws<SystemException>(() => cache.Resolve(SidA));
        Assert.Equal("DOMAIN\\alice", cache.Resolve(SidA));
        Assert.Equal("DOMAIN\\alice", cache.Resolve(SidA));

        Assert.Equal(2, calls);
    }

    [Fact]
    public void Resolve_ConcurrentCalls_ReturnConsistentNames()
    {
        var sids = Enumerable.Range(0, 20).Select(i => $"S-1-5-21-1-2-3-{i}").ToArray();
        var cache = new OwnerNameCache(sid => "DOMAIN\\" + sid[^2..]);

        Parallel.For(0, 10_000, i =>
        {
            var sid = sids[i % sids.Length];
            Assert.Equal("DOMAIN\\" + sid[^2..], cache.Resolve(sid));
        });

        Assert.Equal(sids.Length, cache.Count);
    }

    [Fact]
    public void FileScanner_GetOwner_OnWindows_ReturnsSameNameRepeatedly()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Owner names are only resolved on Windows.");

        var path = Path.Combine(Path.GetTempPath(), $"nf-owner-{Guid.NewGuid():N}.txt");
        File.WriteAllText(path, "x");
        try
        {
            var scanner = new FileScanner();
            var first = scanner.GetOwner(path, false);
            var second = scanner.GetOwner(path, false);

            Assert.False(string.IsNullOrEmpty(first));
            Assert.Equal(first, second);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
