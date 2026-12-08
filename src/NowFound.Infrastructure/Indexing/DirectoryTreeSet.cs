namespace NowFound.Infrastructure.Indexing;

/// <summary>
/// フォルダの集合。あるパスが「集合のフォルダそのもの、またはその配下」かを、親を順にたどって判定する。
/// 判定の計算量はパスの階層の深さに比例し、集合の大きさには依存しない。
/// （全フォルダ × 集合の全件で前方一致を比べると、50 万フォルダ × 1,000 件で 5 億回になるため）
/// </summary>
/// <remarks>Windows のパスに合わせて大文字小文字を区別しない。末尾の区切り文字は無視する（ルート "D:\" は除く）。</remarks>
public sealed class DirectoryTreeSet
{
    private readonly HashSet<string> _directories;

    public DirectoryTreeSet(IEnumerable<string> directories) =>
        _directories = new HashSet<string>(directories.Select(Normalize), StringComparer.OrdinalIgnoreCase);

    public int Count => _directories.Count;

    /// <summary><paramref name="path"/> が集合のフォルダそのもの、またはその配下なら true。</summary>
    public bool ContainsSelfOrAncestor(string path)
    {
        if (_directories.Count == 0)
        {
            return false;
        }

        for (string? current = Normalize(path); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            if (_directories.Contains(current))
            {
                return true;
            }
        }

        return false;
    }

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(path);
}
