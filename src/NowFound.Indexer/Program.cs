using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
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

// 同じ files.db に対する同時実行を防ぐ（毎時と毎日のタスクが重なった場合など）。後から起動した方は何もせずに終了する。
IndexerLock? indexerLock;
try
{
    indexerLock = IndexerLock.TryAcquire(options.FilesDb);
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
{
    logger.LogError(ex, "Could not create the lock file next to files.db");
    Console.Error.WriteLine($"Error: could not create the lock file next to files.db: {ex.Message}");
    nlogFactory.Shutdown();
    return 3;
}

if (indexerLock is null)
{
    logger.LogWarning("Another indexer is already running for {FilesDb}; exiting without changes.", options.FilesDb);
    Console.Error.WriteLine($"Another {programName} is already running for this files.db ({IndexerLock.LockFilePathFor(options.FilesDb)}). Exiting.");
    nlogFactory.Shutdown();
    return 4;
}

using var heldLock = indexerLock;

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

var interceptor = new SqlitePragmaInterceptor();
await using var mainDb = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
    .UseSqlite($"Data Source={options.MainDb};Mode=ReadOnly")
    .Options);
await using var filesDb = new FilesDbContext(new DbContextOptionsBuilder<FilesDbContext>()
    .UseSqlite($"Data Source={options.FilesDb}")
    .AddInterceptors(interceptor)
    .Options);

try
{
    // フル再作成は最新のスキーマで作り直した DB に置き換えるため、既存の files.db へは適用しない（新規のときだけ作る）。
    // 差分実行は既存の files.db に未適用のマイグレーションを適用する（Web は既存の files.db には適用しない）。
    if (options.Full)
    {
        await FilesDbSchema.CreateIfNewAsync(filesDb, cts.Token);
    }
    else
    {
        await filesDb.Database.MigrateAsync(cts.Token);
    }
    var targets = await IndexSynchronizer.LoadTargetsAsync(mainDb, cts.Token);
    logger.LogInformation("Indexer started ({Mode}, parallel {Parallelism})", options.Full ? "full" : "fast", options.Parallelism);
    Console.WriteLine($"Target folders: {targets.Count} ({(options.Full ? "full mode" : "fast mode")}, parallel {options.Parallelism})");

    var scanner = new FileScanner(loggerFactory.CreateLogger<FileScanner>(), options.Parallelism);
    if (options.Full)
    {
        // フル走査は新しい DB に作り直し、完成した中身を files.db に書き写す（Web は書き写しの完了まで以前の内容で検索できる）。
        var rebuild = await new IndexRebuilder(scanner, logger: loggerFactory.CreateLogger<IndexRebuilder>()).RebuildAsync(
            options.FilesDb,
            targets,
            (target, folder) => Console.WriteLine(
                folder.RootMissing
                    ? $"  [rebuild] {target.Path}: not found; existing entries kept"
                    : $"  [rebuild] {target.Path}: {folder.Entries} entries"
                        + (folder.ReadErrors > 0 ? $" ({folder.ReadErrors} read errors; existing entries kept there)" : string.Empty)),
            cts.Token);
        Console.WriteLine($"Done (full rebuild): {rebuild.Entries} entries / kept {rebuild.PreservedEntries} existing entries");
        logger.LogInformation(
            "Done (full rebuild): {Entries} entries / kept {Preserved} existing entries", rebuild.Entries, rebuild.PreservedEntries);
    }
    else
    {
        var result = await new IndexSynchronizer(scanner).SyncAllAsync(
            filesDb,
            targets,
            full: false,
            (target, folderResult, fullScan) => Console.WriteLine(
                $"  [{(fullScan ? "full" : "fast")}] {target.Path}: added {folderResult.Added} / updated {folderResult.Updated} / "
                + $"removed {folderResult.Removed} / unchanged {folderResult.Unchanged} / skipped {folderResult.SkippedDirectories} directories"),
            cts.Token);
        Console.WriteLine($"Done: added {result.Added} / updated {result.Updated} / removed {result.Removed} / unchanged {result.Unchanged}");
        logger.LogInformation(
            "Done: added {Added} / updated {Updated} / removed {Removed} / unchanged {Unchanged}",
            result.Added, result.Updated, result.Removed, result.Unchanged);
    }

    // 検索用の統計情報の更新と WAL の切り詰め。失敗しても収集結果は保存済みなので、警告にとどめて正常終了する。
    // フル再構築では統計情報も書き写し済みなので、WAL の切り詰めだけを行う。
    try
    {
        var maintenance = await FilesDbMaintenance.RunAsync(filesDb, analyze: !options.Full, cts.Token);
        if (!maintenance.CheckpointCompleted)
        {
            logger.LogInformation("The WAL file could not be fully truncated because files.db was being read; it will be applied later.");
        }
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        logger.LogWarning(ex, "Maintenance of files.db (ANALYZE / WAL checkpoint) failed");
        Console.Error.WriteLine($"Warning: maintenance of files.db failed: {ex.Message}");
    }

    return 0;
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
