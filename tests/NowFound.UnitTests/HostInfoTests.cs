using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NowFound.Application.Information;
using NowFound.Infrastructure.Data;
using NowFound.Infrastructure.Information;

namespace NowFound.UnitTests;

public class HostInfoTests
{
    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(1023, "1,023 B")]
    [InlineData(1024, "1.0 KB")]
    [InlineData(1536, "1.5 KB")]
    [InlineData(1_048_576, "1.0 MB")]
    [InlineData(17_179_869_184, "16.0 GB")]
    [InlineData(-1, "")]
    public void ByteSizeFormatter_UsesBinaryUnits(long bytes, string expected) =>
        Assert.Equal(expected, ByteSizeFormatter.Format(bytes));

    [Fact]
    public void ParseCpuName_ReturnsFirstModelName()
    {
        string[] lines =
        [
            "processor\t: 0",
            "vendor_id\t: GenuineIntel",
            "model name\t: Intel(R) Xeon(R) CPU E5-2680 v4 @ 2.40GHz",
            "model name\t: second",
        ];

        Assert.Equal("Intel(R) Xeon(R) CPU E5-2680 v4 @ 2.40GHz", HostInfoService.ParseCpuName(lines));
    }

    [Theory]
    [InlineData("processor : 0", null)]
    [InlineData("model name :   ", null)]
    public void ParseCpuName_WithoutName_ReturnsNull(string line, string? expected) =>
        Assert.Equal(expected, HostInfoService.ParseCpuName([line]));

    [Fact]
    public void CollectHost_ReportsCurrentMachine()
    {
        var host = HostInfoService.CollectHost();

        Assert.Equal(Environment.MachineName, host.MachineName);
        Assert.False(string.IsNullOrWhiteSpace(host.OsDescription));
        Assert.True(host.LogicalProcessors > 0);
        Assert.True(host.TotalMemoryBytes > 0);
        Assert.True(host.ProcessMemoryBytes > 0);
    }

    [Fact]
    public void CollectRuntime_ReportsRunningDotNet()
    {
        var runtime = HostInfoService.CollectRuntime();

        Assert.Contains(".NET", runtime.FrameworkDescription);
        Assert.Equal(Environment.Version.ToString(), runtime.Version);
    }

    [Fact]
    public async Task GetBasic_ReturnsMachineNameAndRuntimeOnly()
    {
        await using var host = await TestHost.CreateAsync();
        await using var scope = host.Services.CreateAsyncScope();

        var basic = scope.ServiceProvider.GetRequiredService<IHostInfoService>().GetBasic();

        Assert.Equal(Environment.MachineName, basic.MachineName);
        Assert.Equal(Environment.Version.ToString(), basic.Runtime.Version);
    }

    /// <summary>検索対象フォルダを main.db に登録する（フォルダごとの DB は、そのフォルダの分だけ表示される）。</summary>
    private static async Task<int> AddFolderAsync(TestHost host, string name)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var settings = scope.ServiceProvider.GetRequiredService<NowFound.Application.Settings.IAdminSettingsService>();
        var path = Path.Combine(Path.GetTempPath(), "hostinfo-" + name);
        await settings.SaveFolderAsync(new NowFound.Application.Settings.FolderEdit { Name = name, Path = path }, TestContext.Current.CancellationToken);
        return (await settings.ListFoldersAsync(TestContext.Current.CancellationToken)).Single(f => f.Name == name).Id;
    }

    [Fact]
    public async Task GetAsync_ReturnsMainOpeAndOneDatabasePerSearchFolder_WithVersionPathAndSize()
    {
        await using var host = await TestHost.CreateAsync();
        var first = await AddFolderAsync(host, "First");
        var second = await AddFolderAsync(host, "Second");
        await using (var seeder = host.CreateSeeder())
        {
            await seeder.AddAsync(first, "/data", "a.txt", ".txt", 10);
            await seeder.AddAsync(first, "/data", "b.txt", ".txt", 20);
            await seeder.AddAsync(first, "/data", "sub", isDirectory: true);
            await seeder.AddAsync(second, "/other", "c.txt", ".txt", 30);
        }

        await using var scope = host.Services.CreateAsyncScope();
        var info = await scope.ServiceProvider.GetRequiredService<IHostInfoService>().GetAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["main", "ope", "files", "files"], info.Databases.Select(d => d.Name));
        Assert.Equal(["First", "Second"], info.Databases.Where(d => d.Name == "files").Select(d => d.Label));
        Assert.All(info.Databases, d =>
        {
            Assert.Equal("SQLite", d.Provider);
            Assert.False(string.IsNullOrWhiteSpace(d.EngineVersion));
            Assert.False(string.IsNullOrWhiteSpace(d.Path));
            Assert.True(d.SizeBytes > 0);
            Assert.False(d.NotIndexed);
        });

        // フォルダごとの DB のパスは folder-{Id}.db。
        Assert.EndsWith($"folder-{first}.db", info.Databases[2].Path);
        Assert.EndsWith($"folder-{second}.db", info.Databases[3].Path);

        // 件数は、そのフォルダの DB の分だけ。
        var firstTables = info.Databases[2].Tables;
        Assert.Equal(3, firstTables.Single(t => t.Table == "Files").Rows);
        Assert.Equal(1, firstTables.Single(t => t.Table == "Directories").Rows);
        Assert.Equal(1, info.Databases[3].Tables.Single(t => t.Table == "Files").Rows);
        Assert.All(info.Databases, d => Assert.NotEmpty(d.Tables));
        Assert.Contains(info.Databases.Single(d => d.Name == "main").Tables, t => t.Table == "AspNetUsers" && t.Rows >= 1);
    }

    private static async Task AnalyzeAsync(DbContext db) =>
        await db.Database.ExecuteSqlRawAsync("PRAGMA analysis_limit=1000; ANALYZE;", TestContext.Current.CancellationToken);

    [Fact]
    public async Task GetAsync_FolderDbWithStatistics_ReadsRowCountsFromStatisticsInsteadOfCounting()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TestHost.CreateAsync();
        var folderId = await AddFolderAsync(host, "Stats");
        await using (var seeder = host.CreateSeeder())
        {
            await seeder.AddAsync(folderId, "/data", "a.txt", ".txt", 10);
            await seeder.AddAsync(folderId, "/data", "b.txt", ".txt", 20);
            await seeder.AddAsync(folderId, "/data/sub", "c.txt", ".txt", 30);
            await AnalyzeAsync(await seeder.DatabaseAsync(folderId)); // Indexer が収集の最後に行う ANALYZE と同じ。

            // ANALYZE の後に増えた行は、次の収集（ANALYZE）までは件数に入らない（COUNT(*) していない）。
            await seeder.AddAsync(folderId, "/data", "late.txt", ".txt", 40);
        }

        await using var scope = host.Services.CreateAsyncScope();
        var info = await scope.ServiceProvider.GetRequiredService<IHostInfoService>().GetAsync(ct);

        var files = info.Databases.Single(d => d.Name == "files").Tables.ToDictionary(t => t.Table);
        Assert.Equal(new TableCount("Files", 3, FromStatistics: true), files["Files"]);
        Assert.Equal(new TableCount("Directories", 2, FromStatistics: true), files["Directories"]);

        // 統計のないテーブル（ANALYZE の時点で空だった IndexState など）は COUNT(*) で数える。
        Assert.Equal(new TableCount("IndexState", 0), files["IndexState"]);
    }

    [Fact]
    public async Task GetAsync_MainAndOperationLogDb_AlwaysCountEvenWithStatistics()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TestHost.CreateAsync();
        await using (var seedScope = host.Services.CreateAsyncScope())
        {
            await AnalyzeAsync(seedScope.ServiceProvider.GetRequiredService<AppDbContext>());
            await AnalyzeAsync(seedScope.ServiceProvider.GetRequiredService<OperationLogDbContext>());
        }

        await using var scope = host.Services.CreateAsyncScope();
        var info = await scope.ServiceProvider.GetRequiredService<IHostInfoService>().GetAsync(ct);

        Assert.All(
            info.Databases.Where(d => d.Name is "main" or "ope").SelectMany(d => d.Tables),
            t => Assert.False(t.FromStatistics, t.Table));
        Assert.Contains(info.Databases.Single(d => d.Name == "main").Tables, t => t.Table == "AspNetUsers" && t.Rows >= 1);
    }

    [Fact]
    public async Task GetAsync_FolderWithoutDatabase_IsReportedAsNotIndexed()
    {
        await using var host = await TestHost.CreateAsync();
        var folderId = await AddFolderAsync(host, "Pending");

        await using var scope = host.Services.CreateAsyncScope();
        var info = await scope.ServiceProvider.GetRequiredService<IHostInfoService>().GetAsync(TestContext.Current.CancellationToken);

        var files = Assert.Single(info.Databases, d => d.Name == "files");
        Assert.True(files.NotIndexed);
        Assert.Equal("Pending", files.Label);
        Assert.EndsWith($"folder-{folderId}.db", files.Path);
        Assert.Null(files.SizeBytes);
        Assert.Null(files.LastScanUtc);
        Assert.Empty(files.Tables);

        // 画面を見るだけでは DB を作らない。
        Assert.False(host.FilesFactory.Exists(folderId));
    }

    [Fact]
    public async Task GetAsync_FolderDb_ReportsTheLastScanTime()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TestHost.CreateAsync();
        var folderId = await AddFolderAsync(host, "Scanned");
        var scannedAt = new DateTime(2026, 12, 1, 3, 4, 5, DateTimeKind.Utc);
        await using (var db = await host.FilesFactory.OpenForWriteAsync(folderId, ct))
        {
            db.IndexStates.Add(new NowFound.Domain.Entities.IndexState
            {
                SearchFolderId = folderId, SettingsHash = "h", LastScanUtc = scannedAt, LastFullScanUtc = scannedAt,
            });
            await db.SaveChangesAsync(ct);
        }

        await using var scope = host.Services.CreateAsyncScope();
        var info = await scope.ServiceProvider.GetRequiredService<IHostInfoService>().GetAsync(ct);

        Assert.Equal(scannedAt, info.Databases.Single(d => d.Name == "files").LastScanUtc);
    }

    [Fact]
    public async Task GetAsync_WithoutSearchFolders_HasOnlyMainAndOperationLog()
    {
        await using var host = await TestHost.CreateAsync();
        await using var scope = host.Services.CreateAsyncScope();

        var info = await scope.ServiceProvider.GetRequiredService<IHostInfoService>().GetAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["main", "ope"], info.Databases.Select(d => d.Name));
    }

    [Fact]
    public async Task GetAsync_EmptyFolderDb_CountsZero()
    {
        await using var host = await TestHost.CreateAsync();
        var folderId = await AddFolderAsync(host, "Empty");
        await (await host.FilesFactory.OpenForWriteAsync(folderId, TestContext.Current.CancellationToken)).DisposeAsync();

        await using var scope = host.Services.CreateAsyncScope();
        var info = await scope.ServiceProvider.GetRequiredService<IHostInfoService>().GetAsync(TestContext.Current.CancellationToken);

        Assert.All(info.Databases.Single(d => d.Name == "files").Tables, t =>
        {
            Assert.Equal(0, t.Rows);
            Assert.False(t.FromStatistics);
        });
    }

    private static async Task SeedScanAsync(TestHost host, int folderId, DateTime lastScan)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await host.FilesFactory.OpenForWriteAsync(folderId, ct);
        db.IndexStates.Add(new NowFound.Domain.Entities.IndexState
        {
            SearchFolderId = folderId, SettingsHash = "h", LastScanUtc = lastScan, LastFullScanUtc = lastScan,
        });
        await db.SaveChangesAsync(ct);
    }

    [Fact]
    public async Task GetFilesUpdated_Admin_ReturnsLatestScanAcrossAllFolders()
    {
        await using var host = await TestHost.CreateAsync();
        var first = await AddFolderAsync(host, "First");
        var second = await AddFolderAsync(host, "Second");
        var older = new DateTime(2026, 10, 1, 1, 0, 0, DateTimeKind.Utc);
        var newer = new DateTime(2026, 10, 5, 2, 30, 0, DateTimeKind.Utc);
        await SeedScanAsync(host, first, older);
        await SeedScanAsync(host, second, newer);

        await using var scope = host.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<IHostInfoService>();

        Assert.Equal(newer, await service.GetFilesUpdatedAsync("any", isAdmin: true, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GetFilesUpdated_NeverIndexed_ReturnsNull()
    {
        await using var host = await TestHost.CreateAsync();
        await AddFolderAsync(host, "First");

        await using var scope = host.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<IHostInfoService>();

        Assert.Null(await service.GetFilesUpdatedAsync("any", isAdmin: true, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GetFilesUpdated_User_OnlyConsidersFoldersAssignedThroughGroups()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TestHost.CreateAsync();
        var assigned = await AddFolderAsync(host, "Assigned");
        var other = await AddFolderAsync(host, "Other");
        var assignedScan = new DateTime(2026, 10, 1, 1, 0, 0, DateTimeKind.Utc);
        await SeedScanAsync(host, assigned, assignedScan);
        await SeedScanAsync(host, other, new DateTime(2026, 10, 9, 1, 0, 0, DateTimeKind.Utc));

        await using var scope = host.Services.CreateAsyncScope();
        var main = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var memberId = await main.Users.Select(u => u.Id).SingleAsync(ct);
        var group = new NowFound.Domain.Entities.Group { Name = "G" };
        group.GroupSearchFolders.Add(new NowFound.Domain.Entities.GroupSearchFolder { SearchFolderId = assigned });
        group.UserGroups.Add(new NowFound.Domain.Entities.UserGroup { UserId = memberId });
        main.Groups.Add(group);
        await main.SaveChangesAsync(ct);
        var service = scope.ServiceProvider.GetRequiredService<IHostInfoService>();

        Assert.Equal(assignedScan, await service.GetFilesUpdatedAsync(memberId, isAdmin: false, ct));
        Assert.Null(await service.GetFilesUpdatedAsync("outsider", isAdmin: false, ct));
    }
}
