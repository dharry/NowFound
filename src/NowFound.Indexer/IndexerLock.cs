using System.Globalization;

namespace NowFound.Indexer;

/// <summary>
/// 同じ files.db に対して Indexer が同時に動かないようにするロック。
/// files.db の隣のロックファイル（files.db.indexer.lock）を共有なしで開いたままにする。
/// </summary>
/// <remarks>
/// 判定はファイルの有無ではなく「開けるか」で行うため、異常終了してファイルが残っても次の実行を妨げない
/// （プロセスが終われば OS が開いていたファイルを閉じる）。別の files.db に対する実行は止めない。
/// 毎時のタスクと毎日のフル走査のタスクは別のタスクなので、タスクスケジューラの設定だけでは同時実行を防げない。
/// </remarks>
public sealed class IndexerLock : IDisposable
{
    private readonly FileStream _stream;

    private IndexerLock(FileStream stream, string path)
    {
        _stream = stream;
        LockFilePath = path;
    }

    /// <summary>ロックファイルのパス。</summary>
    public string LockFilePath { get; }

    /// <summary>files.db に対するロックファイルのパス。</summary>
    public static string LockFilePathFor(string filesDbPath) => Path.GetFullPath(filesDbPath) + ".indexer.lock";

    /// <summary>
    /// ロックを取る。別の Indexer が同じ files.db で動いていれば null。
    /// ロックファイルを置くフォルダがないなど、それ以外の理由で開けない場合は例外を投げる。
    /// </summary>
    public static IndexerLock? TryAcquire(string filesDbPath)
    {
        var path = LockFilePathFor(filesDbPath);
        FileStream stream;
        try
        {
            stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException) when (File.Exists(path))
        {
            // ファイルはあるのに開けない＝ほかのプロセスが開いたまま（実行中）。
            return null;
        }

        // 調査用に、ロックを持っているプロセスと開始時刻を書いておく（判定には使わない）。
        stream.SetLength(0);
        using (var writer = new StreamWriter(stream, leaveOpen: true))
        {
            writer.Write(string.Create(
                CultureInfo.InvariantCulture, $"pid={Environment.ProcessId} started={DateTime.UtcNow:O}"));
        }

        stream.Flush();
        return new IndexerLock(stream, path);
    }

    public void Dispose() => _stream.Dispose();
}
