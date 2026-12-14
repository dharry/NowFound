namespace NowFound.Application.Search;

public enum SearchField
{
    All,
    FileName,
    FolderName,
    Extension,
    ModifiedDate,
    CreatedDate,
    Size,
    Owner,
}

/// <summary>サイズの比較演算子。既定（先頭）は「以上」。</summary>
public enum SizeComparison
{
    GreaterOrEqual,
    GreaterThan,
    LessOrEqual,
    LessThan,
    Equal,
    NotEqual,
}

/// <summary>サイズの単位。1 KB = 1,024 バイト（Windows のエクスプローラーと同じ）。</summary>
public enum SizeUnit
{
    B,
    KB,
    MB,
    GB,
    TB,
}

public enum SearchOperator
{
    And,
    Or,
}

/// <summary>検索条件 1 行分。日付系は From / To、サイズは SizeComparison / SizeValue / SizeUnit、それ以外は Text を使う。</summary>
public sealed class SearchCondition
{
    public SearchField Field { get; set; }
    public string? Text { get; set; }
    public DateTime? From { get; set; }
    public DateTime? To { get; set; }

    public SizeComparison SizeComparison { get; set; }

    /// <summary>サイズの数値（SizeUnit の単位）。小数も可（例: 1.5 MB）。</summary>
    public decimal? SizeValue { get; set; }

    public SizeUnit SizeUnit { get; set; } = SizeUnit.MB;

    /// <summary>
    /// サイズ条件のバイト数。数値が未入力・負・大きすぎる（long に収まらない）場合は null。
    /// 小数は四捨五入して、バイト単位にする。
    /// </summary>
    public long? SizeBytes => ToBytes(SizeValue, SizeUnit);

    /// <summary>
    /// 条件として使えない（無視される）か。サイズは、数値が使える値のときだけ有効。
    /// </summary>
    public bool IsEmpty => Field switch
    {
        SearchField.ModifiedDate or SearchField.CreatedDate => From is null && To is null,
        SearchField.Size => SizeBytes is null,
        _ => string.IsNullOrWhiteSpace(Text),
    };

    /// <summary>サイズは入力されているのに使えない値（負・大きすぎる）。画面で警告するために使う。</summary>
    public bool HasInvalidSize => Field == SearchField.Size && SizeValue is not null && SizeBytes is null;

    public static long? ToBytes(decimal? value, SizeUnit unit)
    {
        if (value is null or < 0)
        {
            return null;
        }

        var multiplier = unit switch
        {
            SizeUnit.KB => 1L << 10,
            SizeUnit.MB => 1L << 20,
            SizeUnit.GB => 1L << 30,
            SizeUnit.TB => 1L << 40,
            _ => 1L,
        };

        try
        {
            var bytes = decimal.Round(value.Value * multiplier, MidpointRounding.AwayFromZero);
            return bytes <= long.MaxValue ? (long)bytes : null;
        }
        catch (OverflowException)
        {
            return null;
        }
    }
}

/// <summary>並べ替えキー。Path は既定（フルパス順）で、列ヘッダーには出さない。</summary>
public enum SearchSortKey
{
    Path,
    Name,
    Folder,
    Size,
    Extension,
    Owner,
    Modified,
    Created,
}

/// <param name="FolderId">
/// 検索する検索対象フォルダ。フォルダごとに DB が別なので、通常は 1 つのフォルダを指定する。
/// null は「すべてのフォルダ」（横断検索）。管理者が横断検索を許可していないときは、結果は空になる。
/// </param>
public sealed record SearchRequest(
    string UserId,
    bool IsAdmin,
    IReadOnlyList<SearchCondition> Conditions,
    SearchOperator Operator,
    int? FolderId,
    string? FolderPath,
    int Page,
    SearchSortKey SortKey = SearchSortKey.Path,
    bool Descending = false,
    TimeZoneInfo? TimeZone = null);

public sealed record SearchResultItem(
    int SearchFolderId,
    string FullPath,
    string Name,
    string FolderPath,
    bool IsDirectory,
    long? Size,
    string Extension,
    string? Owner,
    DateTime ModifiedAt,
    DateTime CreatedAt,
    string? DisplayFullPath = null,
    string? DisplayFolderPath = null)
{
    /// <summary>画面表示・クリップボードコピー用のフルパス。共有フォルダでは UNC。</summary>
    public string CopyPath => DisplayFullPath ?? FullPath;

    /// <summary>画面表示用のフォルダパス。共有フォルダでは UNC。絞り込みには FolderPath を使う。</summary>
    public string ShownFolderPath => DisplayFolderPath ?? FolderPath;
}

/// <summary>検索の件数集計に関する上限。</summary>
public static class SearchLimits
{
    /// <summary>
    /// 件数を数える上限。これを超えるヒットは「上限以上」として扱い、全件は数えない。
    /// 大量データ（数百万件）でヒット件数の集計が全件走査になるのを避けるため。ページ送りもこの件数までに限る。
    /// 管理者の設定で変更でき、これは未設定のときの既定値。
    /// </summary>
    public const int CountLimit = 10_000;

    /// <summary>設定できる上限の最小値。小さすぎると、少し広い検索がすべて並べ替えなしになる。</summary>
    public const int CountLimitMin = 1_000;

    /// <summary>設定できる上限の最大値。大きすぎると、上限内の検索で全ヒットの結合・並べ替えが重くなる。</summary>
    public const int CountLimitMax = 100_000;

    public static bool IsValidCountLimit(int limit) => limit is >= CountLimitMin and <= CountLimitMax;
}

/// <param name="TotalCount">ヒット件数。<paramref name="IsTotalCapped"/> のときは上限値（実際はそれ以上）。</param>
/// <param name="IsTotalCapped">ヒット件数が上限を超えたため、全件を数えていない。</param>
/// <param name="IsUnsorted">
/// 指定の並べ替えを行わず、格納順（Id 順）の先頭から返した。ヒット件数が上限を超えるあいまいな検索で、
/// 全ヒットの結合・並べ替えを避けるため。
/// </param>
/// <param name="Elapsed">検索（件数の集計と該当ページの取得）にかかった時間。検索を実行していないときは null。</param>
/// <param name="NotIndexed">検索対象フォルダの DB がまだない（Indexer が収集していない）ため、検索できなかった。</param>
/// <param name="IsCrossFolder">すべてのフォルダを対象にした検索（横断検索）の結果。</param>
/// <param name="NotIndexedFolders">横断検索で、DB がまだないため検索しなかったフォルダの名前。</param>
public sealed record SearchPage(
    IReadOnlyList<SearchResultItem> Items,
    int Page,
    int PageSize,
    int TotalCount,
    bool IsTotalCapped = false,
    bool IsUnsorted = false,
    TimeSpan? Elapsed = null,
    bool NotIndexed = false,
    bool IsCrossFolder = false,
    IReadOnlyList<string>? NotIndexedFolders = null)
{
    public int TotalPages => PageSize <= 0 ? 0 : (int)Math.Ceiling(TotalCount / (double)PageSize);
}

public sealed record AccessibleFolder(int Id, string Name, string Path);

public sealed record SubFolder(string Name, string Path);

/// <summary>検索とフォルダ閲覧。ユーザーのグループに割り当てられたフォルダのみが対象になる（管理者は全て）。</summary>
public interface ISearchService
{
    Task<IReadOnlyList<AccessibleFolder>> GetAccessibleFoldersAsync(string userId, bool isAdmin, CancellationToken ct = default);

    /// <summary>folderId 直下（parentPath 省略時はルート直下）のサブフォルダ。権限がなければ空。</summary>
    Task<IReadOnlyList<SubFolder>> GetSubFoldersAsync(
        string userId, bool isAdmin, int folderId, string? parentPath, CancellationToken ct = default);

    Task<SearchPage> SearchAsync(SearchRequest request, CancellationToken ct = default);

    /// <summary>
    /// 検索結果を全件、並べ替え順に 1 件ずつ返す（ページ送りなし、件数集計なし）。メモリに溜めずに流すための経路。
    /// 権限・条件は <see cref="SearchAsync"/> と同じ。<paramref name="maxRows"/> を超える分は返さない。
    /// </summary>
    IAsyncEnumerable<SearchResultItem> ExportAsync(SearchRequest request, int maxRows, CancellationToken ct = default);

    /// <summary>ユーザー個別設定 → 管理者既定値 → 100 の順で解決したページサイズ。</summary>
    Task<int> ResolvePageSizeAsync(string userId, CancellationToken ct = default);
}
