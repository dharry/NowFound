using System.Diagnostics;
using NowFound.Indexer;

namespace NowFound.UnitTests;

public sealed class IndexerLockTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"nowfound-lock-{Guid.NewGuid():N}");

    public IndexerLockTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string FilesDb(string name = "files.db") => Path.Combine(_dir, name);

    [Fact]
    public void SecondAcquire_ForSameFilesDb_FailsUntilFirstIsReleased()
    {
        using (var first = IndexerLock.TryAcquire(FilesDb()))
        {
            Assert.NotNull(first);
            Assert.Null(IndexerLock.TryAcquire(FilesDb()));
        }

        using var again = IndexerLock.TryAcquire(FilesDb());
        Assert.NotNull(again);
    }

    [Fact]
    public void DifferentFilesDb_AreLockedIndependently()
    {
        using var a = IndexerLock.TryAcquire(FilesDb("a.db"));
        using var b = IndexerLock.TryAcquire(FilesDb("b.db"));

        Assert.NotNull(a);
        Assert.NotNull(b);
    }

    [Fact]
    public void LockFilePath_IsResolvedToFullPath_SoDifferentSpellingsShareTheLock()
    {
        // カレントディレクトリは変えない（テストは並列に動くため）。表記の違うパスで同じロックになることを確かめる。
        var spelledDifferently = Path.Combine(_dir, ".", "sub", "..", "files.db");
        Assert.Equal(FilesDb() + ".indexer.lock", IndexerLock.LockFilePathFor(spelledDifferently));
        Assert.Equal(Path.GetFullPath("files.db") + ".indexer.lock", IndexerLock.LockFilePathFor("files.db"));

        using var held = IndexerLock.TryAcquire(spelledDifferently);
        Assert.NotNull(held);
        Assert.Null(IndexerLock.TryAcquire(FilesDb()));
    }

    [Fact]
    public void LeftoverLockFile_FromEndedProcess_DoesNotBlock()
    {
        // 異常終了などでロックファイルだけが残っている状態。
        File.WriteAllText(IndexerLock.LockFilePathFor(FilesDb()), "pid=999999");

        using var acquired = IndexerLock.TryAcquire(FilesDb());

        Assert.NotNull(acquired);
    }

    [Fact]
    public void LockFile_RecordsTheOwningProcess()
    {
        using var acquired = IndexerLock.TryAcquire(FilesDb());

        // 共有なしで開いているので、別のハンドルからは読めない。解放してから中身を確かめる。
        acquired!.Dispose();
        Assert.StartsWith($"pid={Environment.ProcessId} ", File.ReadAllText(acquired.LockFilePath));
    }

    [Fact]
    public void MissingFolder_Throws()
    {
        Assert.ThrowsAny<IOException>(() => IndexerLock.TryAcquire(Path.Combine(_dir, "missing", "files.db")));
    }

    [Fact]
    public void RealProcess_WhileAnotherHoldsTheLock_ExitsWithCode4WithoutTouchingFilesDb()
    {
        var dll = typeof(IndexerOptions).Assembly.Location;
        Assert.SkipUnless(
            File.Exists(Path.ChangeExtension(dll, ".runtimeconfig.json")),
            "The indexer's runtime configuration is not in the test output.");

        var mainDb = Path.Combine(_dir, "main.db");
        File.WriteAllText(mainDb, string.Empty); // 存在確認だけを通す（ロックの判定が先に行われる）
        using var held = IndexerLock.TryAcquire(FilesDb());
        Assert.NotNull(held);

        using var process = Process.Start(new ProcessStartInfo("dotnet", $"\"{dll}\" --main-db \"{mainDb}\" --files-db \"{FilesDb()}\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = _dir,
        })!;
        var stderr = process.StandardError.ReadToEnd();
        process.StandardOutput.ReadToEnd();
        Assert.True(process.WaitForExit(30_000), "プロセスが終了しない");

        Assert.Equal(4, process.ExitCode);
        Assert.Contains("already running", stderr);
        Assert.False(File.Exists(FilesDb()));
    }
}
