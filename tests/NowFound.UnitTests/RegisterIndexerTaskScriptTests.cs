using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace NowFound.UnitTests;

/// <summary>deploy/register-indexer-task.ps1 を -DryRun で実行し、登録される引数を確かめる（Windows のみ）。</summary>
public sealed class RegisterIndexerTaskScriptTests
{
    private static string ScriptPath([CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "deploy", "register-indexer-task.ps1"));

    private static (int ExitCode, string Output) Run(string arguments)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The scheduled task script is for Windows.");

        using var process = Process.Start(new ProcessStartInfo(
            "powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -File \"{ScriptPath()}\" {arguments}")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        })!;
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(60_000), "PowerShell が終了しない");
        return (process.ExitCode, output);
    }

    private static string TaskLine(string output, string taskName) =>
        Assert.Single(output.Split('\n'), l => l.Contains($"[DryRun] Task '{taskName}'", StringComparison.Ordinal));

    [Fact]
    public void WithoutParallel_DoesNotPassParallelOption()
    {
        var (exitCode, output) = Run("-DryRun");

        Assert.Equal(0, exitCode);
        Assert.DoesNotContain("--parallel", output);
        Assert.EndsWith("run-indexer.bat\"\"", TaskLine(output, "NowFound Indexer (Hourly)").TrimEnd());
        Assert.EndsWith("--full\"", TaskLine(output, "NowFound Indexer (Daily Full)").TrimEnd());
        Assert.Contains("Nothing was registered", output);
    }

    [Fact]
    public void Parallel_IsPassedToBothTasks()
    {
        var (exitCode, output) = Run("-Parallel 8 -DryRun");

        Assert.Equal(0, exitCode);
        Assert.EndsWith("run-indexer.bat\" --parallel 8\"", TaskLine(output, "NowFound Indexer (Hourly)").TrimEnd());
        Assert.EndsWith("run-indexer.bat\" --full --parallel 8\"", TaskLine(output, "NowFound Indexer (Daily Full)").TrimEnd());
    }

    [Fact]
    public void Parallel_WithDailyOnly_RegistersOnlyDailyTask()
    {
        var (exitCode, output) = Run("-Parallel 2 -DailyOnly -DryRun");

        Assert.Equal(0, exitCode);
        Assert.DoesNotContain("NowFound Indexer (Hourly)", output);
        Assert.Contains("--full --parallel 2", TaskLine(output, "NowFound Indexer (Daily Full)"));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("65")]
    [InlineData("-3")]
    public void Parallel_OutOfRange_IsRejected(string value)
    {
        var (exitCode, output) = Run($"-Parallel {value} -DryRun");

        Assert.Equal(1, exitCode);
        Assert.Contains("-Parallel must be an integer from 1 to 64", output);
        Assert.DoesNotContain("[DryRun] Task", output);
    }

    [Fact]
    public void Unregister_DryRun_ListsTasksWithoutRemoving()
    {
        var (exitCode, output) = Run("-Unregister -DryRun");

        Assert.Equal(0, exitCode);
        Assert.Contains("[DryRun] Would remove task 'NowFound Indexer (Hourly)'", output);
        Assert.Contains("[DryRun] Would remove task 'NowFound Indexer (Daily Full)'", output);
    }
}
