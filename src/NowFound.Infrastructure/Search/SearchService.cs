using System.Diagnostics;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using NowFound.Application;
using NowFound.Application.Indexing;
using NowFound.Application.Search;
using NowFound.Application.Settings;
using NowFound.Domain.Entities;
using NowFound.Infrastructure.Data;
using NowFound.Infrastructure.Indexing;

namespace NowFound.Infrastructure.Search;

public class SearchService(AppDbContext mainDb, IFilesDbFactory files, IAdminSettingsService settings) : ISearchService
{
    /// <summary>FTS5 trigram は 3 文字以上でのみ使える。</summary>
    private const int MinFtsLength = 3;

    /// <summary>
    /// 件数を数える上限の差し替え。null（既定）なら管理者の設定（<see cref="IAdminSettingsService.GetSearchCountLimitAsync"/>）を使う。
    /// テストで設定の範囲外（小さい値）にできるよう init で指定できる。
    /// </summary>
    public int? CountLimit { get; init; }

    public async Task<IReadOnlyList<AccessibleFolder>> GetAccessibleFoldersAsync(
        string userId, bool isAdmin, CancellationToken ct = default) =>
        await AccessibleFolders(userId, isAdmin).OrderBy(f => f.Name)
            .Select(f => new AccessibleFolder(f.Id, f.Name, f.Path))
            .ToListAsync(ct);

    public async Task<IReadOnlyList<SubFolder>> GetSubFoldersAsync(
        string userId, bool isAdmin, int folderId, string? parentPath, CancellationToken ct = default)
    {
        var folder = (await ToAllowedFoldersAsync(AccessibleFolders(userId, isAdmin).Where(f => f.Id == folderId), ct))
            .SingleOrDefault();
        if (folder is null)
        {
            return [];
        }

        var root = folder.Path;

        var parent = string.IsNullOrEmpty(parentPath) ? root : parentPath;
        if (!IsUnderRoot(root, parent))
        {
            return [];
        }

        // まだ収集されていない（DB がない）フォルダは、サブフォルダなし。
        using var filesDb = files.OpenForRead(folderId);
        if (filesDb is null || IsStale(filesDb, folder.SettingsHash))
        {
            return [];
        }

        // フォルダの Id を Path のインデックスで求め、その直下を (DirectoryId, Name) のインデックスで引く。
        var parentIds = filesDb.Directories.Where(d => d.Path == parent).Select(d => d.Id);
        var names = await filesDb.Files.AsNoTracking()
            .Where(f => parentIds.Contains(f.DirectoryId) && f.IsDirectory)
            .OrderBy(f => f.Name)
            .Select(f => f.Name)
            .ToListAsync(ct);
        return [.. names.Select(name => new SubFolder(name, FilePaths.Combine(parent, name)))];
    }

    /// <param name="SettingsHash">現在のフォルダ定義（パス・隠し除外・除外パターン）から求めた、収集設定のハッシュ。</param>
    private sealed record AllowedFolder(int Id, string Path, bool IsShared, string? ShareName, string Name, string SettingsHash);

    /// <summary>フォルダ定義を、収集設定のハッシュ付きの <see cref="AllowedFolder"/> にする。</summary>
    private static async Task<List<AllowedFolder>> ToAllowedFoldersAsync(IQueryable<SearchFolder> folders, CancellationToken ct)
    {
        var rows = await folders
            .Select(f => new
            {
                f.Id, f.Path, f.IsShared, f.ShareName, f.Name, f.ExcludeHidden,
                Patterns = f.ExcludePatterns.Select(p => p.Pattern).ToList(),
            })
            .ToListAsync(ct);
        return [.. rows.Select(r => new AllowedFolder(
            r.Id, r.Path, r.IsShared, r.ShareName, r.Name,
            IndexSynchronizer.ComputeSettingsHash(new IndexTarget(r.Id, r.Path, r.ExcludeHidden, r.Patterns))))];
    }

    /// <summary>
    /// DB の収集設定が現在のフォルダ定義と食い違うか（パスや除外条件の変更後、まだ再収集に成功していない）。
    /// 食い違う索引は旧パスの内容なので、検索・ツリー・出力には使わない。収集状態がない DB は判定できないため古いとしない。
    /// </summary>
    private static bool IsStale(FilesDbContext filesDb, string expectedHash)
    {
        var stored = filesDb.IndexStates.AsNoTracking().Select(s => s.SettingsHash).FirstOrDefault();
        return stored is not null && stored != expectedHash;
    }

    /// <summary>
    /// 条件を適用した問い合わせ。
    /// <paramref name="Query"/> は並べ替え前、<paramref name="InStorageOrder"/> は格納順（Id 順）に並べたもの。
    /// </summary>
    private sealed record PreparedQuery(IQueryable<FileEntry> Query, IQueryable<FileEntry> InStorageOrder);

    /// <summary>検索対象フォルダの DB を開いた状態の問い合わせ。問い合わせを実行し終えるまで DB を開いておき、最後に閉じる。</summary>
    private sealed class OpenedQuery(PreparedQuery prepared, AllowedFolder folder, FilesDbContext db) : IAsyncDisposable
    {
        public PreparedQuery Prepared => prepared;

        public AllowedFolder Folder => folder;

        public FilesDbContext Db => db;

        public ValueTask DisposeAsync() => db.DisposeAsync();
    }

    /// <summary>
    /// 権限・フォルダ絞り込み・検索条件を適用した問い合わせ（並べ替え・ページ送りの前）。検索とエクスポートで共有する。
    /// 検索は必ず 1 つの検索対象フォルダの DB だけを引く。
    /// 閲覧できない・フォルダの配下でない場合は Opened が null（結果は空）。DB がまだない（収集前）場合は NotIndexed が true。
    /// </summary>
    private async Task<(OpenedQuery? Opened, bool NotIndexed)> BuildQueryAsync(SearchRequest request, CancellationToken ct)
    {
        var folder = (await ToAllowedFoldersAsync(
            AccessibleFolders(request.UserId, request.IsAdmin).Where(f => f.Id == request.FolderId), ct)).SingleOrDefault();
        if (folder is null || (!string.IsNullOrEmpty(request.FolderPath) && !IsUnderRoot(folder.Path, request.FolderPath)))
        {
            return (null, false);
        }

        return Open(folder, request);
    }

    /// <summary>フォルダの DB を開いて問い合わせを組み立てる。DB がまだなければ NotIndexed が true。</summary>
    private (OpenedQuery? Opened, bool NotIndexed) Open(AllowedFolder folder, SearchRequest request)
    {
        var filesDb = files.OpenForRead(folder.Id);
        if (filesDb is null)
        {
            return (null, true);
        }

        try
        {
            if (IsStale(filesDb, folder.SettingsHash))
            {
                filesDb.Dispose();
                return (null, true);
            }

            return (new OpenedQuery(BuildPrepared(filesDb, request), folder, filesDb), false);
        }
        catch
        {
            filesDb.Dispose();
            throw;
        }
    }

    private PreparedQuery BuildPrepared(FilesDbContext filesDb, SearchRequest request)
    {
        IQueryable<FileEntry> query = filesDb.Files.AsNoTracking();

        if (!string.IsNullOrEmpty(request.FolderPath))
        {
            // 指定フォルダ自身（親フォルダの中のエントリ）と、その配下すべて。
            // StartsWith は SQLite の LIKE（大文字小文字を区別しない）になりインデックスが使えないため、範囲比較にする。
            // パスは収集時の表記のまま一致させる。
            var exact = request.FolderPath;
            var trimmed = exact.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var (lower, upper) = SubtreeRange(trimmed);
            var parent = Path.GetDirectoryName(trimmed);
            var leaf = Path.GetFileName(trimmed);

            // 対象フォルダ: 自身（指定どおりの表記と末尾の区切り文字を除いた表記）と配下（lower 以上 upper 未満）。
            // まず [trimmed, upper) の 1 つの範囲で Path のインデックスを引き、
            // 範囲に紛れる「名前の前方だけ同じ兄弟」（"reports-old" など）を残りの条件で除く。
            var subtreeIds = filesDb.Directories
                .Where(d => string.Compare(d.Path, trimmed) >= 0 && string.Compare(d.Path, upper) < 0
                    && (d.Path == exact || d.Path == trimmed || string.Compare(d.Path, lower) >= 0))
                .Select(d => d.Id);
            if (parent is null)
            {
                query = query.Where(f => subtreeIds.Contains(f.DirectoryId));
            }
            else
            {
                // 候補のフォルダ（対象フォルダ ＋ 親フォルダ）を 1 つの IN にまとめ、(DirectoryId, Name) のインデックスで引く。
                // 親フォルダの中では、指定フォルダ自身のエントリ（名前 = leaf）だけを残す。
                var parentIds = filesDb.Directories
                    .Where(d => d.Path == parent)
                    .Select(d => d.Id);
                var candidateIds = subtreeIds.Concat(parentIds);
                query = query.Where(f => candidateIds.Contains(f.DirectoryId)
                    && (subtreeIds.Contains(f.DirectoryId) || f.Name == leaf));
            }
        }

        // AND で結ぶ条件のうち 1 つを、FTS の一致 Id を Id 順に流す「起点」にできれば、そこから Files を引く結合にする。
        // IN (SELECT rowid FROM FilesFts ...) は一致をすべて集めてから Files を引くため、一致が数十万件あると
        // 件数の上限（CountLimit）や 1 ページ分に達しても止まれない。起点から順に引けば、上限に達したところで止まる。
        var (drivers, others) = SelectDrivers(request.Conditions, request.Operator);
        var predicate = BuildPredicate(filesDb, others, request.Operator, request.TimeZone);
        if (predicate is not null)
        {
            query = query.Where(predicate);
        }

        if (drivers.Count == 0)
        {
            // フォルダ名（FTS）で絞るときは、一致したフォルダの中身を (DirectoryId, Name) の索引の順に流せる。
            // Id 順に並べると、一致した全フォルダの中身を集めて並べ替えることになる（数千万件で 1 秒近く）。
            var inStorageOrder = OrdersByFolder(request.Conditions, request.Operator)
                ? query.OrderBy(f => f.DirectoryId).ThenBy(f => f.Name)
                : query.OrderBy(f => f.Id);
            return new PreparedQuery(query, inStorageOrder);
        }

        var driverIds = DriverIds(filesDb, drivers);
        var driven = from m in driverIds join f in query on m.Value equals f.Id select f;

        // 格納順は起点の Id（結合の外側の列そのもの）で並べる。f.Id や式で並べると、SQLite は起点の順序を使えず全件を並べ替える。
        var drivenInStorageOrder = from m in driverIds join f in query on m.Value equals f.Id orderby m.Value select f;
        return new PreparedQuery(driven, drivenInStorageOrder);
    }

    /// <summary>
    /// 起点にする条件を選ぶ。
    /// <list type="bullet">
    ///   <item>AND で結ぶ（または条件が 1 つの）とき: FTS を使う「ファイル名」「すべて」（3 文字以上）の最初の 1 つ。</item>
    ///   <item>OR で結ぶとき: すべての条件が Id 順に流せる（FTS の「ファイル名」「すべて」、拡張子）なら、すべて。
    ///   UNION で 1 つの起点にまとめる。1 つでも流せない条件があれば起点にしない（OR の式のまま）。</item>
    /// </list>
    /// フォルダ名だけの条件は起点にしない（一致フォルダの全ファイルを Id 順に並べ直す必要があり、今の IN のほうが速い）。
    /// </summary>
    private static (IReadOnlyList<SearchCondition> Drivers, IReadOnlyList<SearchCondition> Others) SelectDrivers(
        IReadOnlyList<SearchCondition> conditions, SearchOperator op)
    {
        var active = conditions.Where(c => !c.IsEmpty).ToList();
        if (op != SearchOperator.And && active.Count > 1)
        {
            return active.All(IsStreamable) ? (active, []) : ([], conditions);
        }

        var driver = active.FirstOrDefault(IsFts);
        return driver is null ? ([], conditions) : ([driver], [.. active.Where(c => !ReferenceEquals(c, driver))]);
    }

    /// <summary>FTS で引ける「ファイル名」「すべて」（3 文字以上）。</summary>
    private static bool IsFts(SearchCondition c) =>
        c.Field is SearchField.FileName or SearchField.All && c.Text!.Trim().Length >= MinFtsLength;

    /// <summary>一致する Files.Id を Id 順に流せる条件（FTS か、拡張子の等号）。</summary>
    private static bool IsStreamable(SearchCondition c) =>
        IsFts(c) || (c.Field == SearchField.Extension && Extensions(c.Text!).Count > 0);

    /// <summary>格納順を (DirectoryId, Name) にする（AND で結ぶ条件に、FTS を使うフォルダ名がある）。</summary>
    private static bool OrdersByFolder(IReadOnlyList<SearchCondition> conditions, SearchOperator op)
    {
        var active = conditions.Where(c => !c.IsEmpty).ToList();
        return (op == SearchOperator.And || active.Count == 1)
            && active.Any(c => c.Field == SearchField.FolderName && c.Text!.Trim().Length >= MinFtsLength);
    }

    /// <summary>起点のサブクエリの 1 行（Files.Id）。</summary>
    /// <remarks>
    /// SqlQuery&lt;long&gt; だと EF Core が列を CAST(Value AS INTEGER) で包み、並べ替えにも CAST が付いて
    /// SQLite がサブクエリの順序を使えなくなるため、列をそのまま参照できるクラスで受ける。
    /// </remarks>
    private sealed class DriverRow
    {
        public long Value { get; init; }
    }

    /// <summary>
    /// 起点の条件に一致する Files.Id を Id 順に返すサブクエリ。
    /// 各条件の一致（「すべて」はファイル名・フォルダ名・拡張子の 3 つ）を Id 順の UNION にし、
    /// SQLite のマージ（一時表なしの重複除去）で流す。
    /// LIMIT を付けているのは、サブクエリの ORDER BY を SQLite に省かせないため（省かれると全件を一時表に集めてしまう）。
    /// </summary>
    private static IQueryable<DriverRow> DriverIds(FilesDbContext filesDb, IReadOnlyList<SearchCondition> conditions)
    {
        var args = new List<object?>();
        string Arg(object value)
        {
            args.Add(value);
            return "{" + (args.Count - 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + "}";
        }

        var branches = new List<string>();
        foreach (var condition in conditions)
        {
            var text = condition.Text!.Trim();
            switch (condition.Field)
            {
                case SearchField.Extension:
                    // 拡張子ごとに分けると、各分岐が IX_Files_Extension から Id 順に流れる（IN にすると Id 順でなくなる）。
                    branches.AddRange(Extensions(text).Select(e => $"SELECT Id AS Value FROM Files WHERE Extension = {Arg(e)}"));
                    break;

                case SearchField.FileName:
                    branches.Add($"SELECT rowid AS Value FROM FilesFts WHERE FilesFts MATCH {Arg(ToPhrase(text))}");
                    break;

                default:
                {
                    var phrase = Arg(ToPhrase(text));
                    branches.Add($"SELECT rowid AS Value FROM FilesFts WHERE FilesFts MATCH {phrase}");
                    branches.Add(
                        "SELECT Id AS Value FROM Files WHERE DirectoryId IN "
                        + $"(SELECT rowid FROM DirectoriesFts WHERE DirectoriesFts MATCH {phrase})");
                    var ext = text.TrimStart('.').ToLowerInvariant();
                    if (!string.IsNullOrEmpty(ext))
                    {
                        branches.Add($"SELECT Id AS Value FROM Files WHERE Extension = {Arg(ext)}");
                    }

                    break;
                }
            }
        }

        var sql = string.Join("\nUNION\n", branches) + "\nORDER BY 1 LIMIT 9223372036854775807";
        return filesDb.Database.SqlQuery<DriverRow>(FormattableStringFactory.Create(sql, [.. args]));
    }

    /// <summary>
    /// 拡張子の条件の値（カンマ・空白・セミコロン区切り。先頭のドットを除き小文字にする）。
    /// "." だけの値は空文字になり、拡張子のないファイルに一致する。
    /// </summary>
    private static List<string> Extensions(string text) =>
        [.. text.Split([',', ' ', ';', '　'], StringSplitOptions.RemoveEmptyEntries)
            .Select(e => e.TrimStart('.').ToLowerInvariant())
            .Distinct()];

    internal sealed record ResultRow(
        string FolderPath, string Name, bool IsDirectory, long? Size, string Extension,
        string? OwnerName, DateTime ModifiedAt, DateTime CreatedAt);

    private static IQueryable<ResultRow> ToRows(IQueryable<FileEntry> query) =>
        query.Select(f => new ResultRow(
            f.Directory!.Path, f.Name, f.IsDirectory, f.Size, f.Extension,
            f.Owner == null ? null : f.Owner.Name, f.ModifiedAt, f.CreatedAt));

    private static SearchResultItem ToItem(ResultRow i, AllowedFolder share)
    {
        var fullPath = FilePaths.Combine(i.FolderPath, i.Name);
        return new SearchResultItem(
            share.Id, fullPath, i.Name, i.FolderPath, i.IsDirectory,
            i.Size, i.Extension, i.OwnerName, i.ModifiedAt, i.CreatedAt,
            SharePaths.ToDisplayPath(fullPath, share.Path, share.IsShared, share.ShareName, Environment.MachineName),
            SharePaths.ToDisplayPath(i.FolderPath, share.Path, share.IsShared, share.ShareName, Environment.MachineName));
    }

    public async Task<SearchPage> SearchAsync(SearchRequest request, CancellationToken ct = default)
    {
        var started = Stopwatch.GetTimestamp();
        var result = await SearchCoreAsync(request, ct);
        return result with { Elapsed = Stopwatch.GetElapsedTime(started) };
    }

    private async Task<SearchPage> SearchCoreAsync(SearchRequest request, CancellationToken ct)
    {
        var pageSize = await ResolvePageSizeAsync(request.UserId, ct);
        var page = Math.Max(1, request.Page);

        if (request.FolderId is null)
        {
            return await CrossSearchAsync(request, page, pageSize, ct);
        }

        var (opened, notIndexed) = await BuildQueryAsync(request, ct);
        if (opened is null)
        {
            return new SearchPage([], page, pageSize, 0, NotIndexed: notIndexed);
        }

        await using var _ = opened;
        var prepared = opened.Prepared;
        var query = prepared.Query;

        // 全件は数えず、上限 + 1 件まで数えて「上限を超えたか」だけを判定する（数百万件ヒットでも上限件数で打ち切る）。
        var limit = Math.Max(1, CountLimit ?? await settings.GetSearchCountLimitAsync(ct));
        var counted = await query.Take(limit + 1).CountAsync(ct);
        var capped = counted > limit;
        var total = capped ? limit : counted;

        // 上限を超えるページ（深い OFFSET）は問い合わせない。
        if ((long)(page - 1) * pageSize >= total)
        {
            return new SearchPage([], page, pageSize, total, capped, IsUnsorted: capped);
        }

        // あいまいな検索（上限超え）は、全ヒットをフォルダと結合して並べ替えると重いため、
        // 指定の並べ替えをせず主キー（rowid）順に先頭から返す。主キー順は走査順なので、フォルダごとにまとまって並ぶ。
        var ordered = capped ? prepared.InStorageOrder : Order(MatchingById(opened.Db, query), request.SortKey, request.Descending);
        // ページ送りも上限件数までなので、最終ページは上限を超えないよう、残りの件数で切る（横断検索と同じ）。
        var take = (int)Math.Min(pageSize, total - (long)(page - 1) * pageSize);
        var rows = await ToRows(ordered
                .Skip((page - 1) * pageSize)
                .Take(take))
            .ToListAsync(ct);

        return new SearchPage([.. rows.Select(r => ToItem(r, opened.Folder))], page, pageSize, total, capped, IsUnsorted: capped);
    }

    public async IAsyncEnumerable<SearchResultItem> ExportAsync(
        SearchRequest request, int maxRows, [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (request.FolderId is null)
        {
            await foreach (var item in CrossExportAsync(request, maxRows, ct))
            {
                yield return item;
            }

            yield break;
        }

        var (opened, _) = await BuildQueryAsync(request, ct);
        if (opened is null)
        {
            yield break;
        }

        await using var disposeOpened = opened;
        if (maxRows <= 0)
        {
            yield break;
        }

        // 件数集計も全件ロードもせず、リーダーから 1 行ずつ流す。
        var rows = ToRows(Order(opened.Prepared.Query, request.SortKey, request.Descending).Take(maxRows)).AsAsyncEnumerable();
        await foreach (var row in rows.WithCancellation(ct))
        {
            yield return ToItem(row, opened.Folder);
        }
    }

    // ---- 横断検索（すべてのフォルダ） ----
    // フォルダごとに DB が別なので、1 つずつ開いて同じ問い合わせを実行し、閉じる（ATTACH でまとめない）。

    /// <summary>横断検索の対象フォルダ（閲覧できるフォルダを名前・Id 順）。許可されていなければ null。</summary>
    private async Task<List<AllowedFolder>?> CrossTargetsAsync(SearchRequest request, CancellationToken ct)
    {
        if (!await settings.GetCrossFolderSearchAsync(ct))
        {
            return null;
        }

        return await ToAllowedFoldersAsync(
            AccessibleFolders(request.UserId, request.IsAdmin).OrderBy(f => f.Name).ThenBy(f => f.Id), ct);
    }

    /// <summary>横断検索では特定フォルダ配下の絞り込みはしない（フォルダを指定しないため）。</summary>
    private static SearchRequest ForCrossFolder(SearchRequest request) => request with { FolderPath = null };

    private async Task<SearchPage> CrossSearchAsync(SearchRequest request, int page, int pageSize, CancellationToken ct)
    {
        var targets = await CrossTargetsAsync(request, ct);
        if (targets is null)
        {
            return new SearchPage([], page, pageSize, 0, IsCrossFolder: true);
        }

        request = ForCrossFolder(request);
        var limit = Math.Max(1, CountLimit ?? await settings.GetSearchCountLimitAsync(ct));

        // 件数: フォルダを順に数え、全体で上限 + 1 件に達したら、残りのフォルダの DB は開かない。
        var counts = new List<(AllowedFolder Folder, int Count)>();
        var notIndexed = new List<string>();
        var remaining = limit + 1;
        var counted = 0;
        foreach (var folder in targets)
        {
            var (opened, missing) = Open(folder, request);
            if (opened is null)
            {
                if (missing)
                {
                    notIndexed.Add(folder.Name);
                }

                continue;
            }

            int n;
            await using (opened)
            {
                n = await opened.Prepared.Query.Take(remaining).CountAsync(ct);
            }

            if (n > 0)
            {
                counts.Add((folder, n));
                counted += n;
                remaining -= n;
            }

            if (remaining <= 0)
            {
                break;
            }
        }

        var capped = counted > limit;
        var total = capped ? limit : counted;
        SearchPage Result(IReadOnlyList<SearchResultItem> items) =>
            new(items, page, pageSize, total, capped, IsUnsorted: capped, IsCrossFolder: true, NotIndexedFolders: notIndexed);

        var start = (long)(page - 1) * pageSize;
        if (start >= total)
        {
            return Result([]);
        }

        var end = Math.Min(start + pageSize, total);
        var items = new List<SearchResultItem>();

        if (capped)
        {
            // 上限超え: フォルダ順に、各 DB の格納順で連結した並びにする。範囲にかかるフォルダの DB だけを開く。
            long offset = 0;
            foreach (var (folder, n) in counts)
            {
                var folderStart = offset;
                offset += n;
                if (offset <= start)
                {
                    continue;
                }

                if (folderStart >= end)
                {
                    break;
                }

                var skip = (int)Math.Max(0, start - folderStart);
                var take = (int)(Math.Min(end, offset) - folderStart - skip);
                var (opened, _) = Open(folder, request);
                if (opened is null)
                {
                    continue;
                }

                await using (opened)
                {
                    var rows = await ToRows(opened.Prepared.InStorageOrder.Skip(skip).Take(take)).ToListAsync(ct);
                    items.AddRange(rows.Select(r => ToItem(r, folder)));
                }
            }

            return Result(items);
        }

        // 上限以内: 各 DB を指定の並べ替えで流し、順に突き合わせて（k 件のマージ）、開始位置まで読み飛ばしてページ分だけ取る。
        // 候補を全件ためて並べ替えず、メモリは DB の数に比例する程度。各 DB の読み取りは「開始 + ページサイズ」件までで打ち切る。
        var skipped = 0L;
        await foreach (var (row, folder) in MergeFoldersAsync(counts.Select(c => c.Folder), request, (int)end, matchById: true, ct))
        {
            if (skipped++ < start)
            {
                continue;
            }

            items.Add(ToItem(row, folder));
            if (items.Count >= pageSize)
            {
                break;
            }
        }

        return Result(items);
    }

    /// <summary>
    /// 横断検索のエクスポート。各 DB を指定の並べ替えで流し、順に突き合わせて 1 本にまとめる（k 件のマージ）。
    /// 最大行数に達したら止める。まとめている間は、対象フォルダの DB の読み取りを開いたままにする。
    /// </summary>
    private async IAsyncEnumerable<SearchResultItem> CrossExportAsync(
        SearchRequest request, int maxRows, [EnumeratorCancellation] CancellationToken ct)
    {
        var targets = await CrossTargetsAsync(request, ct);
        if (targets is null || maxRows <= 0)
        {
            yield break;
        }

        request = ForCrossFolder(request);
        var written = 0;
        await foreach (var (row, folder) in MergeFoldersAsync(targets, request, maxRows, matchById: false, ct))
        {
            yield return ToItem(row, folder);
            if (++written >= maxRows)
            {
                yield break;
            }
        }
    }

    /// <summary>
    /// フォルダごとの DB を指定の並べ替えで流し、先頭の行を優先度付きキューで突き合わせて 1 本にまとめる（k 件のマージ）。
    /// 次の行の選択は DB の数に対して対数時間。同順位は、先に開いたフォルダ（渡した順）を先にする。
    /// 読み終えた DB はすぐに閉じ、途中で打ち切られたときも、開いている DB をすべて閉じる。
    /// </summary>
    /// <param name="perFolderLimit">1 つの DB から読む最大行数。</param>
    /// <param name="matchById">ページ表示用に、ヒットした Id から行を引く形（<see cref="MatchingById"/>）で並べ替える。</param>
    private async IAsyncEnumerable<(ResultRow Row, AllowedFolder Folder)> MergeFoldersAsync(
        IEnumerable<AllowedFolder> folders, SearchRequest request, int perFolderLimit, bool matchById,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var comparison = RowComparison(request.SortKey, request.Descending);
        var queue = new PriorityQueue<MergeStream, MergeStream>(Comparer<MergeStream>.Create((a, b) =>
        {
            var c = comparison(a.Enumerator.Current, b.Enumerator.Current);
            return c != 0 ? c : a.Order.CompareTo(b.Order);
        }));
        var streams = new List<MergeStream>();
        try
        {
            foreach (var folder in folders)
            {
                var (opened, _) = Open(folder, request);
                if (opened is null)
                {
                    continue;
                }

                var ordered = matchById
                    ? Order(MatchingById(opened.Db, opened.Prepared.Query), request.SortKey, request.Descending)
                    : Order(opened.Prepared.Query, request.SortKey, request.Descending);
                var enumerator = ToRows(ordered.Take(perFolderLimit)).AsAsyncEnumerable().GetAsyncEnumerator(ct);
                var stream = new MergeStream(opened, enumerator, streams.Count);
                streams.Add(stream);
                if (await enumerator.MoveNextAsync())
                {
                    queue.Enqueue(stream, stream);
                }
                else
                {
                    await stream.CloseAsync();
                }
            }

            while (queue.TryDequeue(out var best, out _))
            {
                yield return (best.Enumerator.Current, best.Opened.Folder);
                if (await best.Enumerator.MoveNextAsync())
                {
                    queue.Enqueue(best, best);
                }
                else
                {
                    await best.CloseAsync();
                }
            }
        }
        finally
        {
            foreach (var stream in streams)
            {
                await stream.CloseAsync();
            }
        }
    }

    private sealed class MergeStream(OpenedQuery opened, IAsyncEnumerator<ResultRow> enumerator, int order)
    {
        public OpenedQuery Opened => opened;

        public IAsyncEnumerator<ResultRow> Enumerator => enumerator;

        public int Order => order;

        private bool _closed;

        /// <summary>読み取りと DB を閉じる（何度呼んでもよい）。</summary>
        public async ValueTask CloseAsync()
        {
            if (_closed)
            {
                return;
            }

            _closed = true;
            await enumerator.DisposeAsync();
            await opened.DisposeAsync();
        }
    }

    /// <summary>
    /// SQL の並べ替え（<see cref="Order"/>）と同じ順にする比較。文字列は序数比較（SQLite の BINARY）、
    /// NULL は昇順で先頭、同順位はフォルダパス・名前の昇順。複数の DB の結果をメモリ上でまとめるときに使う。
    /// </summary>
    internal static Comparison<ResultRow> RowComparison(SearchSortKey key, bool descending) => (a, b) =>
    {
        var primary = key switch
        {
            SearchSortKey.Name => CompareText(a.Name, b.Name),
            SearchSortKey.Folder => CompareText(a.FolderPath, b.FolderPath),
            SearchSortKey.Size => Nullable.Compare(a.Size, b.Size),
            SearchSortKey.Extension => CompareText(a.Extension, b.Extension),
            SearchSortKey.Owner => CompareText(a.OwnerName, b.OwnerName),
            SearchSortKey.Modified => a.ModifiedAt.CompareTo(b.ModifiedAt),
            SearchSortKey.Created => a.CreatedAt.CompareTo(b.CreatedAt),
            _ => CompareText(a.FolderPath, b.FolderPath) is var f and not 0 ? f : CompareText(a.Name, b.Name),
        };
        if (primary != 0)
        {
            return descending ? -primary : primary;
        }

        var byFolder = CompareText(a.FolderPath, b.FolderPath);
        return byFolder != 0 ? byFolder : CompareText(a.Name, b.Name);
    };

    private static int CompareText(string? a, string? b) =>
        a is null ? (b is null ? 0 : -1) : b is null ? 1 : string.CompareOrdinal(a, b);

    /// <summary>
    /// 一致するエントリを、Id の集合（IN サブクエリ）を通して引き直す。件数が上限以内と分かっているページの取得で使う。
    /// 条件のまま Directories と結合して並べ替えると、SQLite が並べ替えを省こうとして「フォルダをパス順に全件たどり、
    /// 各フォルダの中身を調べる」計画を選ぶことがあり、一致が少なくても全件を読む（数千万件で数秒）。
    /// 先に一致する Id を集めさせると、条件の索引で引いてから、その分だけを結合して並べ替える。
    /// </summary>
    private static IQueryable<FileEntry> MatchingById(FilesDbContext filesDb, IQueryable<FileEntry> query)
    {
        var ids = query.Select(f => f.Id);
        return filesDb.Files.AsNoTracking().Where(f => ids.Contains(f.Id));
    }

    /// <summary>指定キーで並べ替える。同順位はフォルダパス・名前順（インデックス適用可能なカラム別ソート）で安定させる。</summary>
    private static IQueryable<FileEntry> Order(IQueryable<FileEntry> query, SearchSortKey key, bool descending)
    {
        IOrderedQueryable<FileEntry> ordered = (key, descending) switch
        {
            (SearchSortKey.Name, false) => query.OrderBy(f => f.Name),
            (SearchSortKey.Name, true) => query.OrderByDescending(f => f.Name),
            (SearchSortKey.Folder, false) => query.OrderBy(f => f.Directory!.Path),
            (SearchSortKey.Folder, true) => query.OrderByDescending(f => f.Directory!.Path),
            (SearchSortKey.Size, false) => query.OrderBy(f => f.Size),
            (SearchSortKey.Size, true) => query.OrderByDescending(f => f.Size),
            (SearchSortKey.Extension, false) => query.OrderBy(f => f.Extension),
            (SearchSortKey.Extension, true) => query.OrderByDescending(f => f.Extension),
            (SearchSortKey.Owner, false) => query.OrderBy(f => f.Owner == null ? null : f.Owner.Name),
            (SearchSortKey.Owner, true) => query.OrderByDescending(f => f.Owner == null ? null : f.Owner.Name),
            (SearchSortKey.Modified, false) => query.OrderBy(f => f.ModifiedAt),
            (SearchSortKey.Modified, true) => query.OrderByDescending(f => f.ModifiedAt),
            (SearchSortKey.Created, false) => query.OrderBy(f => f.CreatedAt),
            (SearchSortKey.Created, true) => query.OrderByDescending(f => f.CreatedAt),
            (_, true) => query.OrderByDescending(f => f.Directory!.Path).ThenByDescending(f => f.Name),
            _ => query.OrderBy(f => f.Directory!.Path).ThenBy(f => f.Name),
        };

        return ordered.ThenBy(f => f.Directory!.Path).ThenBy(f => f.Name);
    }

    public async Task<int> ResolvePageSizeAsync(string userId, CancellationToken ct = default)
    {
        var own = await mainDb.Users.AsNoTracking().Where(u => u.Id == userId)
            .Select(u => u.PageSize).SingleOrDefaultAsync(ct);
        return own is { } size && PageSizeLimits.IsValid(size) ? size : await settings.GetDefaultPageSizeAsync(ct);
    }

    private IQueryable<SearchFolder> AccessibleFolders(string userId, bool isAdmin) =>
        isAdmin
            ? mainDb.SearchFolders.AsNoTracking()
            : mainDb.SearchFolders.AsNoTracking().Where(f =>
                f.GroupSearchFolders.Any(gs => gs.Group!.UserGroups.Any(ug => ug.UserId == userId)));

    /// <summary>
    /// フォルダ配下（"folder\" で始まるパス）を表す範囲 [lower, upper)。upper は末尾の区切り文字を次の文字にしたもの。
    /// SQLite の既定の比較（BINARY）では、"folder\" で始まる文字列はすべてこの範囲に入り、それ以外は入らない。
    /// </summary>
    internal static (string Lower, string Upper) SubtreeRange(string folder)
    {
        var separator = Path.DirectorySeparatorChar;
        return (folder + separator, folder + (char)(separator + 1));
    }

    private static bool IsUnderRoot(string root, string path)
    {
        var trimmedRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return path.Equals(root, StringComparison.OrdinalIgnoreCase)
            || path.Equals(trimmedRoot, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(trimmedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private Expression<Func<FileEntry, bool>>? BuildPredicate(
        FilesDbContext filesDb, IReadOnlyList<SearchCondition> conditions, SearchOperator op, TimeZoneInfo? timeZone)
    {
        Expression<Func<FileEntry, bool>>? combined = null;
        foreach (var condition in conditions.Where(c => !c.IsEmpty))
        {
            var next = BuildCondition(filesDb, condition, timeZone);
            combined = combined is null ? next : Combine(combined, next, op);
        }

        return combined;
    }

    private Expression<Func<FileEntry, bool>> BuildCondition(FilesDbContext filesDb, SearchCondition c, TimeZoneInfo? timeZone)
    {
        switch (c.Field)
        {
            case SearchField.Extension:
            {
                var extensions = Extensions(c.Text!);
                return f => extensions.Contains(f.Extension);
            }

            case SearchField.ModifiedDate:
            {
                var (from, to) = DateRange(c, timeZone);
                return f => (from == null || f.ModifiedAt >= from) && (to == null || f.ModifiedAt < to);
            }

            case SearchField.CreatedDate:
            {
                var (from, to) = DateRange(c, timeZone);
                return f => (from == null || f.CreatedAt >= from) && (to == null || f.CreatedAt < to);
            }

            case SearchField.Size:
                return SizeCondition(c.SizeComparison, c.SizeBytes!.Value);

            case SearchField.Owner:
            {
                // オーナー名は Owners 表（数百件）で先に絞り、OwnerId の索引で引く。
                // Files と結合して名前を比べると、一致するオーナーが少ないときに全件を読む（数千万件で数秒）。
                var ownerIds = filesDb.Owners.Where(LikeCondition<OwnerEntry>(o => o.Name, c.Text!.Trim())).Select(o => o.Id);
                return f => f.OwnerId != null && ownerIds.Contains(f.OwnerId.Value);
            }

            case SearchField.FileName:
                return NameCondition(filesDb, c.Text!.Trim());

            case SearchField.FolderName:
                return FolderCondition(filesDb, c.Text!.Trim());

            case SearchField.All:
            default:
                return AllCondition(filesDb, c.Text!.Trim());
        }
    }

    /// <summary>
    /// 「すべて」検索（キーワード検索）。
    /// 3文字以上は FTS5（ファイル名・フォルダ名）と拡張子一致を SQL の UNION で結合し、
    /// Files テーブルのフルスキャンを回避して Id のインデックス走査で取得する。
    /// 3文字未満は FTS5 が使えないため LIKE によるフォールバックを行う。
    /// </summary>
    private Expression<Func<FileEntry, bool>> AllCondition(FilesDbContext filesDb, string text)
    {
        var ext = text.TrimStart('.').ToLowerInvariant();

        if (text.Length >= MinFtsLength)
        {
            var phrase = ToPhrase(text);
            IQueryable<long> matchingIds;

            if (!string.IsNullOrEmpty(ext))
            {
                matchingIds = filesDb.Database.SqlQuery<long>($"""
                    SELECT rowid AS Value FROM FilesFts WHERE FilesFts MATCH {phrase}
                    UNION
                    SELECT Id AS Value FROM Files WHERE DirectoryId IN (SELECT rowid FROM DirectoriesFts WHERE DirectoriesFts MATCH {phrase})
                    UNION
                    SELECT Id AS Value FROM Files WHERE Extension = {ext}
                    """);
            }
            else
            {
                matchingIds = filesDb.Database.SqlQuery<long>($"""
                    SELECT rowid AS Value FROM FilesFts WHERE FilesFts MATCH {phrase}
                    UNION
                    SELECT Id AS Value FROM Files WHERE DirectoryId IN (SELECT rowid FROM DirectoriesFts WHERE DirectoriesFts MATCH {phrase})
                    """);
            }

            return f => matchingIds.Contains(f.Id);
        }

        var inName = NameCondition(filesDb, text);
        var inFolder = FolderCondition(filesDb, text);
        if (!string.IsNullOrEmpty(ext))
        {
            Expression<Func<FileEntry, bool>> extMatch = f => f.Extension == ext;
            return Combine(Combine(inName, inFolder, SearchOperator.Or), extMatch, SearchOperator.Or);
        }

        return Combine(inName, inFolder, SearchOperator.Or);
    }

    /// <summary>
    /// サイズの比較。サイズを持たないフォルダ（Size が null）は、どの比較にも一致しない。
    /// 「等しくない」でもフォルダが紛れ込まないよう、null でないことを明示する。
    /// </summary>
    private static Expression<Func<FileEntry, bool>> SizeCondition(SizeComparison comparison, long bytes) => comparison switch
    {
        SizeComparison.GreaterThan => f => f.Size != null && f.Size > bytes,
        SizeComparison.LessOrEqual => f => f.Size != null && f.Size <= bytes,
        SizeComparison.LessThan => f => f.Size != null && f.Size < bytes,
        SizeComparison.Equal => f => f.Size != null && f.Size == bytes,
        SizeComparison.NotEqual => f => f.Size != null && f.Size != bytes,
        _ => f => f.Size != null && f.Size >= bytes,
    };

    /// <summary>ファイル名の部分一致。3 文字以上は FTS5（trigram）、それ未満は LIKE。</summary>
    private Expression<Func<FileEntry, bool>> NameCondition(FilesDbContext filesDb, string text)
    {
        if (text.Length >= MinFtsLength)
        {
            var phrase = ToPhrase(text);
            var ids = filesDb.Database.SqlQuery<long>($"SELECT rowid AS Value FROM FilesFts WHERE FilesFts MATCH {phrase}");
            return f => ids.Contains(f.Id);
        }

        return LikeCondition<FileEntry>(f => f.Name, text);
    }

    /// <summary>
    /// フォルダパスの部分一致。パスは Directories 表に 1 回だけ保存しているため、フォルダ側の FTS で
    /// 一致したフォルダを求め、そこに含まれるエントリを対象にする。
    /// </summary>
    private Expression<Func<FileEntry, bool>> FolderCondition(FilesDbContext filesDb, string text)
    {
        if (text.Length >= MinFtsLength)
        {
            var phrase = ToPhrase(text);
            var directoryIds = filesDb.Database.SqlQuery<int>(
                $"SELECT rowid AS Value FROM DirectoriesFts WHERE DirectoriesFts MATCH {phrase}");
            return f => directoryIds.Contains(f.DirectoryId);
        }

        // 3 文字未満も、フォルダ表（ファイル数より桁違いに少ない）で先に絞ってから DirectoryId で引く。
        // Files と結合してパスを比べると、ファイルごとにフォルダを引くことになる。
        var likeIds = filesDb.Directories.Where(LikeCondition<DirectoryEntry>(d => d.Path, text)).Select(d => d.Id);
        return f => likeIds.Contains(f.DirectoryId);
    }

    /// <summary>FTS5 のフレーズ（ダブルクォートで囲み、中の " は二重にする）。演算子や記号を文字として扱う。</summary>
    private static string ToPhrase(string text) => "\"" + text.Replace("\"", "\"\"") + "\"";

    private static Expression<Func<T, bool>> LikeCondition<T>(Expression<Func<T, string>> selector, string text)
    {
        var pattern = "%" + text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
        var body = Expression.Call(
            typeof(DbFunctionsExtensions), nameof(DbFunctionsExtensions.Like), Type.EmptyTypes,
            Expression.Constant(EF.Functions), selector.Body, Expression.Constant(pattern), Expression.Constant("\\"));
        return Expression.Lambda<Func<T, bool>>(body, selector.Parameters);
    }

    private static (DateTime? From, DateTime? To) DateRange(SearchCondition c, TimeZoneInfo? timeZone) =>
        DateTimeRange.ToUtc(c.From, c.To, timeZone);

    private static Expression<Func<FileEntry, bool>> Combine(
        Expression<Func<FileEntry, bool>> left, Expression<Func<FileEntry, bool>> right, SearchOperator op)
    {
        var parameter = left.Parameters[0];
        var rightBody = new ParameterReplacer(right.Parameters[0], parameter).Visit(right.Body);
        var body = op == SearchOperator.And
            ? Expression.AndAlso(left.Body, rightBody)
            : Expression.OrElse(left.Body, rightBody);
        return Expression.Lambda<Func<FileEntry, bool>>(body, parameter);
    }

    private sealed class ParameterReplacer(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : base.VisitParameter(node);
    }
}
