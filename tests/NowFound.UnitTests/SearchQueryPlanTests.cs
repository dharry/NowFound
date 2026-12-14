using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NowFound.Application.Search;
using NowFound.Application.Settings;
using NowFound.Application.Users;
using NowFound.Infrastructure.Data;
using NowFound.Infrastructure.Search;

namespace NowFound.UnitTests;

/// <summary>
/// 数千万件の検索対象フォルダの DB で、検索が全件を読まずに索引で引くこと（実行計画）を確かめる。
/// SQLite の計画は件数ではなく統計情報（sqlite_stat1）で決まるため、2,000 万件の DB を
/// Indexer と同じ ANALYZE（analysis_limit 付き）で集計した統計を差し込み、少ない行のまま大規模と同じ計画を再現する。
/// </summary>
public sealed class SearchQueryPlanTests : IAsyncLifetime
{
    /// <summary>2,000 万件・54 万フォルダ・300 オーナーの DB の統計（PRAGMA analysis_limit=1000; ANALYZE の結果）。</summary>
    private static readonly (string Table, string Index, string Stat)[] LargeStats =
    [
        ("Directories", "IX_Directories_Path", "544015 1"),
        ("Files", "IX_Files_CreatedAt", "20005767 1"),
        ("Files", "IX_Files_DirectoryId_Name", "20005767 24 1"),
        ("Files", "IX_Files_Extension", "20005767 1001"),
        ("Files", "IX_Files_ModifiedAt", "20005767 1"),
        ("Files", "IX_Files_OwnerId", "20005767 1001"),
        ("Files", "IX_Files_Size", "20005767 154"),
        ("Owners", "IX_Owners_Name", "300 1"),
    ];

    private static readonly string Root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "plan-main"));
    private static readonly string OtherRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "plan-other"));

    private TestHost _host = null!;
    private IServiceScope _scope = null!;
    private string _adminId = null!;
    private string _memberId = null!;
    private int _folderId;

    public async ValueTask InitializeAsync()
    {
        _host = await TestHost.CreateAsync();
        _scope = _host.Services.CreateScope();
        var sp = _scope.ServiceProvider;
        var users = sp.GetRequiredService<IUserAdminService>();
        var settings = sp.GetRequiredService<IAdminSettingsService>();

        await users.CreateAsync(new CreateUserRequest("member@example.com", "Passw0rd!", false, false));
        var all = await users.ListAsync();
        _adminId = all.Single(u => u.IsAdmin).Id;
        _memberId = all.Single(u => u.Email == "member@example.com").Id;

        await settings.SaveFolderAsync(new FolderEdit { Name = "Main", Path = Root });
        await settings.SaveFolderAsync(new FolderEdit { Name = "Other", Path = OtherRoot });
        var folders = await settings.ListFoldersAsync();
        _folderId = folders.Single(f => f.Name == "Main").Id;
        var otherId = folders.Single(f => f.Name == "Other").Id;
        await settings.SaveGroupAsync(new GroupEdit { Name = "G", UserIds = [_memberId], FolderIds = [_folderId, otherId] });

        await using var seeder = _host.CreateSeeder();
        await seeder.AddAsync(_folderId, Root, "report.xlsx", "xlsx", 100, new DateTime(2026, 1, 10, 0, 0, 0, DateTimeKind.Utc), "CORP\\alice");
        await seeder.AddAsync(_folderId, Path.Combine(Root, "sub"), "big.iso", "iso", 6L << 30, new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc), "CORP\\bob");
        await seeder.AddAsync(otherId, OtherRoot, "memo.txt", "txt", 5, new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc));

        await InjectLargeStatisticsAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _scope.Dispose();
        await _host.DisposeAsync();
    }

    private async Task InjectLargeStatisticsAsync()
    {
        var dbPath = _host.FilesFactory.PathFor(_folderId);
        await using (var connection = new SqliteConnection($"Data Source={dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "ANALYZE; DELETE FROM sqlite_stat1;";
            await command.ExecuteNonQueryAsync();
            command.CommandText = "INSERT INTO sqlite_stat1(tbl, idx, stat) VALUES ($tbl, $idx, $stat)";
            var tbl = command.Parameters.Add("$tbl", SqliteType.Text);
            var idx = command.Parameters.Add("$idx", SqliteType.Text);
            var stat = command.Parameters.Add("$stat", SqliteType.Text);
            foreach (var (table, index, value) in LargeStats)
            {
                (tbl.Value, idx.Value, stat.Value) = (table, index, value);
                await command.ExecuteNonQueryAsync();
            }
        }

        // 統計は接続を開くときに読み込まれるため、このフォルダの DB のプールに残った接続を捨てる。
        SqliteTestCleanup.ReleaseFolderDatabasePools(dbPath);
    }

    private static SearchCondition C(SearchField field, string? text = null) => new() { Field = field, Text = text };

    /// <summary>検索を実行し、フォルダの DB に発行した各 SQL の実行計画（EXPLAIN QUERY PLAN の detail）を返す。</summary>
    private async Task<(SearchPage Page, List<List<string>> Plans)> SearchWithPlansAsync(
        bool admin, SearchOperator op, int folderId, params SearchCondition[] conditions)
    {
        var ct = TestContext.Current.CancellationToken;
        var sp = _scope.ServiceProvider;
        var recorder = new PlanRecorder();
        var search = new SearchService(
            sp.GetRequiredService<AppDbContext>(), _host.CreateFilesFactory(b => b.AddInterceptors(recorder)), sp.GetRequiredService<IAdminSettingsService>());

        var page = await search.SearchAsync(
            new SearchRequest(admin ? _adminId : _memberId, admin, conditions, op, folderId, null, 1), ct);
        return (page, recorder.Plans);
    }

    /// <summary>
    /// Files・Directories を全件たどる手順があるか。"SCAN 名前"（索引の全件走査 "SCAN 名前 USING ... INDEX" を含む）のうち、
    /// 計画内のサブクエリ（CO-ROUTINE / MATERIALIZE）と、件数の少ない Owners（別名 o, o0, ...）を除いたもの。
    /// </summary>
    private static bool ScansLargeTable(List<string> plan)
    {
        var subqueries = plan
            .Select(d => System.Text.RegularExpressions.Regex.Match(d, @"^(?:CO-ROUTINE|MATERIALIZE) (\S+)"))
            .Where(m => m.Success)
            .Select(m => m.Groups[1].Value)
            .ToHashSet();
        return plan
            .Select(d => System.Text.RegularExpressions.Regex.Match(d, @"^SCAN (\S+)(?:$| USING (?:COVERING )?INDEX)"))
            .Where(m => m.Success)
            .Select(m => m.Groups[1].Value)
            .Any(name => !subqueries.Contains(name) && !System.Text.RegularExpressions.Regex.IsMatch(name, @"^o\d*$"));
    }

    public static TheoryData<string, SearchCondition, string> SelectiveConditions => new()
    {
        { "サイズ", new SearchCondition { Field = SearchField.Size, SizeValue = 5, SizeUnit = SizeUnit.GB }, "IX_Files_Size" },
        {
            "作成日時",
            new SearchCondition { Field = SearchField.CreatedDate, From = new DateTime(2026, 1, 31), To = new DateTime(2026, 1, 31) },
            "IX_Files_CreatedAt"
        },
        {
            "更新日時",
            new SearchCondition { Field = SearchField.ModifiedDate, From = new DateTime(2026, 2, 1), To = new DateTime(2026, 2, 1) },
            "IX_Files_ModifiedAt"
        },
        { "オーナー", C(SearchField.Owner, "bob"), "IX_Files_OwnerId" },
        { "拡張子", C(SearchField.Extension, "iso"), "IX_Files_Extension" },
    };

    [Theory]
    [MemberData(nameof(SelectiveConditions))]
    public async Task SelectiveCondition_UsesItsIndex_AndNeverScansFilesOrDirectories(
        string label, SearchCondition condition, string expectedIndex)
    {
        foreach (var admin in new[] { true, false })
        {
            var (page, plans) = await SearchWithPlansAsync(admin, SearchOperator.And, _folderId, condition);

            Assert.Equal(["big.iso"], page.Items.Select(i => i.Name));
            Assert.Equal(2, plans.Count); // 件数とページ
            Assert.All(plans, plan =>
            {
                Assert.Contains(plan, d => d.Contains(expectedIndex, StringComparison.Ordinal));
                Assert.False(ScansLargeTable(plan), $"{label}: {string.Join(" / ", plan)}");
            });
        }
    }

    [Fact]
    public async Task NoCondition_FolderBrowse_OverTheCountLimit_PagesInStorageOrderWithoutSorting()
    {
        var ct = TestContext.Current.CancellationToken;
        var sp = _scope.ServiceProvider;
        var recorder = new PlanRecorder();
        var search = new SearchService(
            sp.GetRequiredService<AppDbContext>(), _host.CreateFilesFactory(b => b.AddInterceptors(recorder)), sp.GetRequiredService<IAdminSettingsService>())
        {
            CountLimit = 1,
        };

        var page = await search.SearchAsync(new SearchRequest(_adminId, true, [], SearchOperator.And, _folderId, null, 1), ct);

        // フォルダの DB はそのフォルダだけを持つので、絞り込みの索引は要らない。件数は上限で打ち切って数え、並べ替えずに返す。
        Assert.True(page.IsUnsorted);
        Assert.DoesNotContain(recorder.Plans[1], d => d.Contains("TEMP B-TREE FOR ORDER BY", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EveryFolderDatabase_HasNoFolderIdIndexToMislead_TheQueryPlan()
    {
        // 以前は、共有の DB の SearchFolderId の索引が選ばれて、日時やサイズの索引が使われなかった。
        await using var db = await _host.FilesFactory.OpenForWriteAsync(_folderId, TestContext.Current.CancellationToken);
        var indexes = await db.Database
            .SqlQueryRaw<string>("SELECT name AS Value FROM sqlite_master WHERE type = 'index'")
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.DoesNotContain(indexes, name => name.Contains("SearchFolderId", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OrOfFileNameAndExtension_StreamsFromFtsAndExtensionIndex()
    {
        var (page, plans) = await SearchWithPlansAsync(
            true, SearchOperator.Or, _folderId, C(SearchField.FileName, "report"), C(SearchField.Extension, "iso"));

        Assert.Equal(["big.iso", "report.xlsx"], page.Items.Select(i => i.Name).Order());
        Assert.All(plans, plan =>
        {
            Assert.Contains(plan, d => d.Contains("MERGE (UNION)", StringComparison.Ordinal));
            Assert.Contains(plan, d => d.Contains("IX_Files_Extension", StringComparison.Ordinal));
            Assert.False(ScansLargeTable(plan), string.Join(" / ", plan));
        });
    }

    [Fact]
    public async Task FolderName_Capped_PagesInFolderOrderWithoutSorting()
    {
        var ct = TestContext.Current.CancellationToken;
        var sp = _scope.ServiceProvider;
        var recorder = new PlanRecorder();
        var search = new SearchService(
            sp.GetRequiredService<AppDbContext>(), _host.CreateFilesFactory(b => b.AddInterceptors(recorder)), sp.GetRequiredService<IAdminSettingsService>())
        {
            CountLimit = 1,
        };

        var page = await search.SearchAsync(
            new SearchRequest(_adminId, true, [C(SearchField.FolderName, "plan-main")], SearchOperator.And, _folderId, null, 1), ct);

        Assert.True(page.IsUnsorted);
        var pagePlan = recorder.Plans[1];
        Assert.Contains(pagePlan, d => d.Contains("IX_Files_DirectoryId_Name", StringComparison.Ordinal));
        Assert.DoesNotContain(pagePlan, d => d.Contains("TEMP B-TREE FOR ORDER BY", StringComparison.Ordinal));
    }

    /// <summary>フォルダの DB に発行した SQL の実行計画を、同じ接続・同じパラメーターで EXPLAIN QUERY PLAN して記録する。</summary>
    private sealed class PlanRecorder : DbCommandInterceptor
    {
        public List<List<string>> Plans { get; } = [];

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            await RecordAsync(command, cancellationToken);
            return result;
        }

        public override async ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        {
            await RecordAsync(command, cancellationToken);
            return result;
        }

        private async Task RecordAsync(DbCommand command, CancellationToken ct)
        {
            if (!command.CommandText.Contains("\"Files\"", StringComparison.Ordinal))
            {
                return;
            }

            await using var explain = command.Connection!.CreateCommand();
            explain.Transaction = command.Transaction;
            explain.CommandText = "EXPLAIN QUERY PLAN " + command.CommandText;
            foreach (SqliteParameter p in command.Parameters)
            {
                explain.Parameters.Add(new SqliteParameter(p.ParameterName, p.Value ?? DBNull.Value));
            }

            List<string> plan = [];
            await using (var reader = await explain.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                {
                    plan.Add(reader.GetString(3));
                }
            }

            Plans.Add(plan);
        }
    }
}
