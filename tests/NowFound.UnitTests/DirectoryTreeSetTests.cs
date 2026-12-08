using NowFound.Infrastructure.Indexing;

namespace NowFound.UnitTests;

public sealed class DirectoryTreeSetTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "nf-tree");

    private static string P(params string[] parts) => Path.Combine([Root, .. parts]);

    [Fact]
    public void Empty_ContainsNothing()
    {
        var set = new DirectoryTreeSet([]);

        Assert.Equal(0, set.Count);
        Assert.False(set.ContainsSelfOrAncestor(P("a")));
    }

    [Fact]
    public void Self_AndDescendants_AreContained()
    {
        var set = new DirectoryTreeSet([P("a", "b")]);

        Assert.True(set.ContainsSelfOrAncestor(P("a", "b")));
        Assert.True(set.ContainsSelfOrAncestor(P("a", "b", "c")));
        Assert.True(set.ContainsSelfOrAncestor(P("a", "b", "c", "d", "e.txt")));
    }

    [Fact]
    public void Ancestors_SiblingsAndSamePrefixNames_AreNotContained()
    {
        var set = new DirectoryTreeSet([P("a", "b")]);

        Assert.False(set.ContainsSelfOrAncestor(P("a")));
        Assert.False(set.ContainsSelfOrAncestor(Root));
        Assert.False(set.ContainsSelfOrAncestor(P("a", "c")));
        Assert.False(set.ContainsSelfOrAncestor(P("a", "bc")));
        Assert.False(set.ContainsSelfOrAncestor(P("a", "b-other", "x")));
    }

    [Fact]
    public void Comparison_IgnoresCaseAndTrailingSeparator()
    {
        var set = new DirectoryTreeSet([P("Docs", "Reports") + Path.DirectorySeparatorChar]);

        Assert.True(set.ContainsSelfOrAncestor(P("docs", "reports")));
        Assert.True(set.ContainsSelfOrAncestor(P("DOCS", "REPORTS", "2026") + Path.DirectorySeparatorChar));
    }

    [Fact]
    public void DriveRoot_ContainsEverythingUnderIt()
    {
        var driveRoot = Path.GetPathRoot(Root)!;
        var set = new DirectoryTreeSet([driveRoot]);

        Assert.True(set.ContainsSelfOrAncestor(driveRoot));
        Assert.True(set.ContainsSelfOrAncestor(P("a", "b")));
    }

    [Fact]
    public void ManyDirectories_AreMatchedCorrectly()
    {
        var failed = Enumerable.Range(0, 1000).Select(i => P($"failed{i}")).ToList();
        var set = new DirectoryTreeSet(failed);

        var hits = Enumerable.Range(0, 50_000)
            .Count(i => set.ContainsSelfOrAncestor(P($"failed{i % 2000}", "x", "y")));

        // failed0 ～ failed999 の配下だけが一致する（failed1000 ～ failed1999 は一致しない）。
        Assert.Equal(25_000, hits);
    }
}
