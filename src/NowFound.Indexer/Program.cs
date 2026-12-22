using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NowFound.Application.Indexing;
using NowFound.Indexer;
using NowFound.Infrastructure.Data;
using NowFound.Infrastructure.Indexing;
using NLog.Config;
using NLog.Extensions.Logging;
using NLog.Targets;

var programName = typeof(IndexerOptions).Assembly.GetName().Name ?? "NowFound.Indexer";
var options = IndexerOptions.Parse(args);

// -h / --help は、他の引数に誤りがあっても使い方を表示して正常終了する。
if (options.ShowHelp)
{
    Console.WriteLine(IndexerOptions.Usage(programName));
    return 0;
}

if (options.Errors.Count > 0)
{
    foreach (var error in options.Errors)
    {
        Console.Error.WriteLine(error);
    }

    Console.Error.WriteLine($"For usage, run: {programName} --help");
    return 1;
}

if (!File.Exists(options.MainDb))
{
    Console.Error.WriteLine($"main.db not found: {options.MainDb}");
    Console.Error.WriteLine($"Specify the Web console's main.db with --main-db (usage: {programName} --help)");
    return 1;
}

// 警告（アクセスできず飛ばした項目）とエラーを logs ディレクトリへ出力する。日ごと（indexer-YYYY-MM-DD.log）にファイルを分け、31 世代を保持する。
var nlogConfig = new LoggingConfiguration();
nlogConfig.AddRule(NLog.LogLevel.Info, NLog.LogLevel.Fatal, new FileTarget("file")
{
    FileName = Path.Combine(AppContext.BaseDirectory, "logs", "indexer-${shortdate}.log"),
    Layout = "${longdate} [${level:uppercase=true}] ${logger:shortName=true} ${message} ${exception:format=tostring}",
    MaxArchiveFiles = 31,
    Encoding = System.Text.Encoding.UTF8,
});
using var nlogFactory = new NLog.LogFactory { Configuration = nlogConfig };
using var loggerFactory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Information).AddProvider(new NLogLoggerProvider(new NLogProviderOptions(), nlogFactory)));
var logger = loggerFactory.CreateLogger("Indexer");

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

await using var mainDb = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
    .UseSqlite($"Data Source={options.MainDb};Mode=ReadOnly")
    .Options);

try
{
    var targets = await IndexSynchronizer.LoadTargetsAsync(mainDb, cts.Token);
    var onlyFolders = options.Folders ?? [];
    var unknown = IndexRunner.FindUnknownFolders(targets, onlyFolders);
    if (unknown.Count > 0)
    {
        Console.Error.WriteLine($"No such search folder ID in main.db: {string.Join(", ", unknown)}");
        return 1;
    }

    var selectedCount = onlyFolders.Count == 0 ? targets.Count : onlyFolders.Count;
    logger.LogInformation("Indexer started ({Mode}, parallel {Parallelism})", options.Full ? "full" : "fast", options.Parallelism);
    Console.WriteLine($"Target folders: {selectedCount} ({(options.Full ? "full mode" : "fast mode")}, parallel {options.Parallelism})");

    var scanner = new FileScanner(loggerFactory.CreateLogger<FileScanner>(), options.Parallelism);
    var runner = new IndexRunner(new FilesDbFactory(options.FilesDir), scanner, loggerFactory);
    var result = await runner.RunAsync(
        targets,
        onlyFolders,
        options.Full,
        folder => Console.WriteLine(Describe(folder)),
        cts.Token,
        async token => [.. (await IndexSynchronizer.LoadTargetsAsync(mainDb, token)).Select(t => t.SearchFolderId)]);

    foreach (var id in result.RemovedDatabases)
    {
        Console.WriteLine($"  [removed] folder-{id}.db (search folder {id} no longer exists)");
    }

    // 差分更新したフォルダと、作り直したフォルダ（フル走査、または DB がまだなかったもの）を、それぞれまとめる。
    var synced = result.Folders.Where(f => f.Sync is not null).Select(f => f.Sync!).Aggregate(SyncResult.Empty, (a, b) => a + b);
    var rebuilt = result.Folders.Where(f => f.Rebuild is not null).Select(f => f.Rebuild!).ToList();
    if (result.Folders.Any(f => f.Sync is not null))
    {
        Console.WriteLine($"Done: added {synced.Added} / updated {synced.Updated} / removed {synced.Removed} / unchanged {synced.Unchanged}");
        logger.LogInformation(
            "Done: added {Added} / updated {Updated} / removed {Removed} / unchanged {Unchanged}",
            synced.Added, synced.Updated, synced.Removed, synced.Unchanged);
    }

    if (rebuilt.Count > 0)
    {
        var entries = rebuilt.Sum(r => r.Entries);
        var preserved = rebuilt.Sum(r => r.PreservedEntries);
        Console.WriteLine($"Done (rebuilt): {entries} entries / kept {preserved} existing entries");
        logger.LogInformation("Done (rebuilt): {Entries} entries / kept {Preserved} existing entries", entries, preserved);
    }

    // 失敗とスキップの両方があるときは、どちらも表示したうえで、失敗（3）を優先して返す。
    if (result.AnyFailed)
    {
        var failed = string.Join(", ", result.Folders.Where(f => f.Status == FolderRunStatus.Failed).Select(f => f.Target.SearchFolderId));
        logger.LogError("Finished with errors: search folder(s) {FolderIds} failed", failed);
        Console.Error.WriteLine($"Failed search folder(s) {failed} (see the log in the logs directory for details). Exiting with code 3.");
    }

    if (result.AnySkipped)
    {
        var skipped = result.Folders.Where(f => f.Status == FolderRunStatus.SkippedLocked).Select(f => f.Target.SearchFolderId);
        Console.Error.WriteLine(
            $"Skipped search folder(s) {string.Join(", ", skipped)}: another {programName} is processing the same folder DB."
            + (result.AnyFailed ? string.Empty : " Exiting with code 4."));
    }

    return result.AnyFailed ? 3 : result.AnySkipped ? 4 : 0;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("Interrupted.");
    logger.LogWarning("Interrupted.");
    return 2;
}
catch (Exception ex)
{
    logger.LogError(ex, "Indexer terminated abnormally");
    Console.Error.WriteLine($"Error: {ex.Message} (see the log in the logs directory for details)");
    return 3;
}
finally
{
    // バッファを書き出してログファイルを閉じる。
    nlogFactory.Shutdown();
}

static string Describe(FolderRunResult folder)
{
    var path = folder.Target.Path;
    switch (folder.Status)
    {
        case FolderRunStatus.SkippedLocked:
            return $"  [skipped] {path}: another Indexer is processing this folder's DB";
        case FolderRunStatus.Failed:
            return $"  [failed] {path}: {folder.Error!.Message}";
        case FolderRunStatus.Rebuilt:
            var rebuild = folder.Rebuild!;
            return rebuild.RootMissing
                ? $"  [rebuild] {path}: not found; existing entries kept"
                : $"  [rebuild] {path}: {rebuild.Entries} entries"
                    + (rebuild.ReadErrors > 0 ? $" ({rebuild.ReadErrors} read errors; existing entries kept there)" : string.Empty);
        default:
            var sync = folder.Sync!;
            return $"  [{(folder.FullScan ? "full" : "fast")}] {path}: added {sync.Added} / updated {sync.Updated} / "
                + $"removed {sync.Removed} / unchanged {sync.Unchanged} / skipped {sync.SkippedDirectories} directories";
    }
}
