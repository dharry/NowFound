using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace NowFound.UnitTests;

/// <summary>installer/installer.iss が、配布するスクリプトと同じ名前を使っていることを確かめる。</summary>
public sealed partial class InstallerScriptTests
{
    private static string Read(string relativePath, [CallerFilePath] string thisFile = "") =>
        File.ReadAllText(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relativePath)));

    private static string Installer() => Read("installer/installer.iss");

    private static string Section(string text, string start, string end)
    {
        var from = text.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0, $"{start} がない");
        var to = text.IndexOf(end, from, StringComparison.Ordinal);
        Assert.True(to > from, $"{end} がない");
        return text[from..to];
    }

    [Theory]
    [InlineData("HourlyTaskName")]
    [InlineData("DailyTaskName")]
    public void TaskNames_MatchTheRegistrationScript(string name)
    {
        var script = Read("deploy/register-indexer-task.ps1");
        var registered = Regex.Match(script, $@"\[string\]\${name} = '([^']+)'").Groups[1].Value;

        Assert.NotEmpty(registered);
        Assert.Contains($"{name} = '{registered}';", Installer());
    }

    [Fact]
    public void MainDbName_MatchesTheWebSettings()
    {
        var settings = Read("src/NowFound.Web/appsettings.json");
        var webName = Regex.Match(settings, @"""MainDb"": ""Data Source=\.\./data/(\w+)\.db""").Groups[1].Value;
        var installerName = MainDbDefine().Match(Installer()).Groups[1].Value;

        Assert.NotEmpty(webName);
        Assert.Equal(webName, installerName);
    }

    [Fact]
    public void Update_StopsTheIndexerProcessAsWellAsTheTask()
    {
        var installer = Installer();
        var command = Section(installer, "function StopIndexerCommand", "function InitializeSetup");
        var prepare = Section(installer, "function PrepareToInstall", "procedure RegisterWebService");

        // タスクを停止しても cmd.exe の子の dotnet は残るため、プロセスも止める。
        Assert.Contains("Stop-ScheduledTask", command);
        Assert.Contains("NowFound.Indexer.dll", command);
        Assert.Contains("Stop-Process", command);
        Assert.Contains("StopIndexerCommand", prepare);
    }

    [GeneratedRegex(@"#define MainDb\s+""(\w+)""")]
    private static partial Regex MainDbDefine();
}
