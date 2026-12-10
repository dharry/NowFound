namespace NowFound.Application.Search;

/// <summary>
/// 検索語の最小文字数（管理者の設定、全ユーザー共通）。短い語での検索は重くなるため、種別ごとに制限できる。
/// 1 は制限なし。日付・サイズは文字数と関係しないため対象外。
/// </summary>
public sealed record SearchMinLengthSettings(int All, int FileName, int FolderName, int Extension, int Owner)
{
    public const int Min = 1;
    public const int Max = 10;

    /// <summary>既定はすべて制限なし（設定前と同じ動き）。</summary>
    public static SearchMinLengthSettings Default { get; } = new(Min, Min, Min, Min, Min);

    /// <summary>最小文字数を設定できる種別（画面の表示順）。</summary>
    public static IReadOnlyList<SearchField> Fields { get; } =
        [SearchField.All, SearchField.FileName, SearchField.FolderName, SearchField.Extension, SearchField.Owner];

    public bool IsValid => Fields.All(f => For(f) is >= Min and <= Max);

    /// <summary>種別の最小文字数。対象外の種別は制限なし（<see cref="Min"/>）。</summary>
    public int For(SearchField field) => field switch
    {
        SearchField.All => All,
        SearchField.FileName => FileName,
        SearchField.FolderName => FolderName,
        SearchField.Extension => Extension,
        SearchField.Owner => Owner,
        _ => Min,
    };

    /// <summary>
    /// 最小文字数に満たない条件の種別と、その最小文字数（種別ごとに 1 つ、条件の順）。空の条件は見ない。
    /// 文字数は前後の空白を除いた文字（サロゲートペアは 1 文字）で数える。拡張子は区切りごとの値を先頭のドットを除いて数え、
    /// "."（拡張子なし）は対象外。
    /// </summary>
    public IReadOnlyList<(SearchField Field, int MinLength)> FindTooShort(IEnumerable<SearchCondition> conditions) =>
    [
        .. conditions
            .Where(c => !c.IsEmpty && For(c.Field) > Min && IsTooShort(c.Field, c.Text!, For(c.Field)))
            .Select(c => (c.Field, For(c.Field)))
            .Distinct(),
    ];

    private static bool IsTooShort(SearchField field, string text, int minLength) => field == SearchField.Extension
        ? text.Split([',', ' ', ';', '　'], StringSplitOptions.RemoveEmptyEntries)
            .Select(e => e.TrimStart('.'))
            .Any(e => e.Length > 0 && Length(e) < minLength)
        : Length(text.Trim()) < minLength;

    private static int Length(string text) => text.EnumerateRunes().Count();
}
