using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NowFound.Application.Indexing;

namespace NowFound.Infrastructure.Indexing;

/// <summary>指定フォルダ配下を走査してファイル／フォルダ情報を列挙する。</summary>
/// <param name="maxDegreeOfParallelism">
/// 同時に列挙するフォルダの数（1 ～ <see cref="MaxParallelismLimit"/>）。1 なら 1 スレッドで順に走査する。
/// ネットワーク共有（SMB）では 1 件ごとの応答待ちが大半を占めるため、複数フォルダを同時に列挙すると速くなる。
/// </param>
public class FileScanner(ILogger<FileScanner>? logger = null, int maxDegreeOfParallelism = 1)
{
    /// <summary>並列度の上限。</summary>
    public const int MaxParallelismLimit = 64;

    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    /// <summary>SID → アカウント名の変換結果（1 回の走査の間、同じ SID は 1 度だけ問い合わせる）。</summary>
    private readonly OwnerNameCache _ownerNames = new(TranslateSid);

    private readonly EnumerationOptions _enumerationOptions = new()
    {
        // 読めないディレクトリを黙って飛ばさず、例外として受けて警告ログに残すため false にする（再帰しないので影響は対象ディレクトリのみ）。
        IgnoreInaccessible = false,
        AttributesToSkip = 0,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
    };

    /// <summary>同時に列挙するフォルダの数。</summary>
    public int MaxDegreeOfParallelism { get; } = Math.Clamp(maxDegreeOfParallelism, 1, MaxParallelismLimit);

    /// <summary>1 フォルダ分の走査結果（直下のエントリと、読み取りエラー）。</summary>
    private sealed record DirectoryBatch(List<ScannedEntry> Entries, List<(string Path, Exception Error)> Errors);

    /// <summary>
    /// 配下を走査して列挙する。同じフォルダ直下のエントリは必ず連続して返す（呼び出し側はフォルダ単位で突き合わせるため）。
    /// 並列走査のときフォルダの順序は不定になるが、フォルダ内のまとまりは崩さない。
    /// </summary>
    /// <param name="cache">
    /// 指定すると、前回と更新日時が同じディレクトリの直下は読み直さずサブディレクトリだけ辿る。
    /// 並列走査では複数スレッドから同時に呼ばれる。
    /// </param>
    /// <param name="onError">
    /// 読み取りエラー（IOException / UnauthorizedAccessException）発生時に呼び出されるコールバック。
    /// 並列走査でも列挙を受け取るスレッドで呼ぶ。そのフォルダのエントリを返す前に呼ぶ。
    /// </param>
    /// <param name="includeOwners">
    /// true なら各エントリのオーナーも取得する（<see cref="ScannedEntry.OwnerResolved"/> が true になる）。
    /// オーナーの取得（ファイルごとのアクセス制御情報の読み取り）は走査の中で最も重いため、並列走査ではワーカー側で並列に行う。
    /// </param>
    public virtual IEnumerable<ScannedEntry> Scan(
        IndexTarget target, IScanCache? cache = null, Action<string, Exception>? onError = null, bool includeOwners = false)
    {
        var root = new DirectoryInfo(target.Path);
        if (!root.Exists)
        {
            yield break;
        }

        var matcher = new ExcludeMatcher(target.ExcludePatterns);
        var batches = MaxDegreeOfParallelism == 1
            ? ScanSequential(root, target, matcher, cache, includeOwners)
            : ScanParallel(root, target, matcher, cache, includeOwners);

        foreach (var batch in batches)
        {
            foreach (var (path, error) in batch.Errors)
            {
                onError?.Invoke(path, error);
            }

            foreach (var entry in batch.Entries)
            {
                yield return entry;
            }
        }
    }

    /// <summary>1 スレッドで深さ優先に走査する。</summary>
    private IEnumerable<DirectoryBatch> ScanSequential(
        DirectoryInfo root, IndexTarget target, ExcludeMatcher matcher, IScanCache? cache, bool includeOwners)
    {
        var pending = new Stack<DirectoryInfo>();
        pending.Push(root);
        var subdirectories = new List<DirectoryInfo>();

        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            subdirectories.Clear();
            var batch = ScanDirectory(dir, target, matcher, cache, includeOwners, subdirectories);
            foreach (var sub in subdirectories)
            {
                pending.Push(sub);
            }

            yield return batch;
        }
    }

    /// <summary>
    /// 複数のワーカーでフォルダ単位に並列走査する。各ワーカーはフォルダ 1 つ分をまとめて結果キューへ入れ、
    /// 見つけたサブフォルダを作業キューへ積む。結果キューは上限付きで、受け取り側が遅いとワーカーは待つ（メモリを抑える）。
    /// </summary>
    private IEnumerable<DirectoryBatch> ScanParallel(
        DirectoryInfo root, IndexTarget target, ExcludeMatcher matcher, IScanCache? cache, bool includeOwners)
    {
        using var cts = new CancellationTokenSource();

        // 後入れ先出し（深さ優先寄り）にして、同時に抱える未処理フォルダの数を抑える。
        using var work = new BlockingCollection<DirectoryInfo>(new ConcurrentStack<DirectoryInfo>());
        using var results = new BlockingCollection<DirectoryBatch>(boundedCapacity: MaxDegreeOfParallelism * 2);

        // 作業キューに積んだが、まだ処理し終えていないフォルダの数。0 になったら走査完了。
        var outstanding = 1;
        Exception? failure = null;
        work.Add(root);

        void Worker()
        {
            var subdirectories = new List<DirectoryInfo>();
            try
            {
                foreach (var dir in work.GetConsumingEnumerable(cts.Token))
                {
                    subdirectories.Clear();
                    var batch = ScanDirectory(dir, target, matcher, cache, includeOwners, subdirectories);

                    // 自分の分を減らす前にサブフォルダの分を増やす（途中で 0 にならないように）。
                    foreach (var sub in subdirectories)
                    {
                        Interlocked.Increment(ref outstanding);
                        work.Add(sub);
                    }

                    results.Add(batch, cts.Token);

                    if (Interlocked.Decrement(ref outstanding) == 0)
                    {
                        work.CompleteAdding();
                        results.CompleteAdding();
                    }
                }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                // 受け取り側の中断、または他のワーカーの失敗による停止。
            }
            catch (Exception ex)
            {
                // 想定外の失敗は受け取り側で再送出する（順次走査で例外が伝わるのと同じ扱い）。
                Interlocked.CompareExchange(ref failure, ex, null);
                cts.Cancel();
            }
        }

        var workers = new Task[MaxDegreeOfParallelism];
        for (var i = 0; i < workers.Length; i++)
        {
            // ファイルシステムの列挙は同期 API のため、スレッドプールを塞がないよう専用スレッドで動かす。
            workers[i] = Task.Factory.StartNew(
                Worker, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        try
        {
            while (TryTake(results, cts.Token, out var batch))
            {
                yield return batch;
            }
        }
        finally
        {
            // 受け取り側が途中でやめた場合（例外・中断）も、ワーカーを止めて終わるのを待つ。
            cts.Cancel();
            Task.WaitAll(workers);
        }

        if (failure is not null)
        {
            ExceptionDispatchInfo.Throw(failure);
        }
    }

    private static bool TryTake(BlockingCollection<DirectoryBatch> results, CancellationToken ct, out DirectoryBatch batch)
    {
        try
        {
            return results.TryTake(out batch!, Timeout.Infinite, ct);
        }
        catch (OperationCanceledException)
        {
            batch = null!;
            return false;
        }
    }

    /// <summary>
    /// フォルダ 1 つ分を走査する。直下のエントリと読み取りエラーを返し、辿るべきサブフォルダを <paramref name="subdirectories"/> に入れる。
    /// 並列走査では複数スレッドから同時に呼ばれる。
    /// </summary>
    private DirectoryBatch ScanDirectory(
        DirectoryInfo dir, IndexTarget target, ExcludeMatcher matcher, IScanCache? cache, bool includeOwners,
        List<DirectoryInfo> subdirectories)
    {
        var batch = new DirectoryBatch([], []);

        void Add(ScannedEntry entry) => batch.Entries.Add(includeOwners
            ? entry with { Owner = GetOwner(entry.FullPath, entry.IsDirectory), OwnerResolved = true }
            : entry);

        void Skip(string path, Exception ex)
        {
            LogSkipped(path, ex);
            batch.Errors.Add((path, ex));
        }

        if (cache is not null && cache.TryGetUnchanged(dir.FullName, dir.LastWriteTimeUtc, out var knownSubdirectories))
        {
            foreach (var path in knownSubdirectories)
            {
                try
                {
                    var sub = new DirectoryInfo(path);
                    if (!sub.Exists)
                    {
                        continue;
                    }

                    // 親を読み直さなくても、サブディレクトリ自身の時刻は更新して返す。
                    // （サブ直下のファイル追加などで時刻が変わっていると、次回以降も毎回再走査になってしまう）
                    Add(new ScannedEntry(
                        sub.Name, dir.FullName, sub.FullName, true, null, string.Empty, Owner: null,
                        sub.LastWriteTimeUtc, sub.CreationTimeUtc));

                    // シンボリックリンク等によるループを避けるため、リンク先は辿らない。
                    if (sub.LinkTarget is null)
                    {
                        subdirectories.Add(sub);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Skip(path, ex);
                }
            }

            // ハイブリッド差分スキャン: ディレクトリの mtime が一致していても、直下ファイルの上書き編集（mtime/size変更）を検知するため直下ファイルのみ走査する
            IEnumerable<FileInfo> files;
            try
            {
                files = dir.EnumerateFiles("*", _enumerationOptions);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Skip(dir.FullName, ex);
                return batch;
            }

            foreach (var file in files)
            {
                AddEntry(file);
            }

            return batch;
        }

        IEnumerable<FileSystemInfo> children;
        try
        {
            children = dir.EnumerateFileSystemInfos("*", _enumerationOptions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Skip(dir.FullName, ex);
            return batch;
        }

        foreach (var child in children)
        {
            AddEntry(child);
        }

        return batch;

        void AddEntry(FileSystemInfo child)
        {
            try
            {
                if (CreateEntry(child, dir, matcher, target.ExcludeHidden, subdirectories) is { } entry)
                {
                    Add(entry);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 走査中の削除・権限変更などで 1 件だけ読めない場合は、その項目だけ飛ばして続行する。
                Skip(child.FullName, ex);
            }
        }
    }

    /// <summary>
    /// 1 件分のエントリを作る。除外対象なら null。読み取りに失敗した場合は IOException / UnauthorizedAccessException を投げる。
    /// 辿るべきサブディレクトリは <paramref name="subdirectories"/> に追加する。並列走査では複数スレッドから同時に呼ばれる。
    /// </summary>
    protected virtual ScannedEntry? CreateEntry(
        FileSystemInfo child, DirectoryInfo dir, ExcludeMatcher matcher, bool excludeHidden, ICollection<DirectoryInfo> subdirectories)
    {
        var isDirectory = child is DirectoryInfo;
        if (matcher.IsExcluded(child.Name, isDirectory) || (excludeHidden && IsHidden(child)))
        {
            return null;
        }

        if (isDirectory)
        {
            // NTFS では、列挙で得られるディレクトリの時刻（親のインデックスの写し）が実際より遅れて反映される。
            // 枝刈りの判定に使うため、ディレクトリだけは取り直して最新の時刻を使う。
            child.Refresh();
            if (child.LinkTarget is null)
            {
                subdirectories.Add((DirectoryInfo)child);
            }
        }

        return new ScannedEntry(
            child.Name,
            dir.FullName,
            child.FullName,
            isDirectory,
            isDirectory ? null : ((FileInfo)child).Length,
            isDirectory ? string.Empty : child.Extension.TrimStart('.').ToLowerInvariant(),
            Owner: null,
            child.LastWriteTimeUtc,
            child.CreationTimeUtc);
    }

    private void LogSkipped(string path, Exception ex) =>
        _logger.LogWarning(ex, "Skipped because it could not be accessed: {Path} ({Reason})", path, ex.Message);

    /// <summary>
    /// オーナー名を取得する。Windows 以外、または取得できない場合は null。
    /// 並列走査で includeOwners のときは、複数のワーカーから同時に呼ばれる。
    /// </summary>
    public virtual string? GetOwner(string fullPath, bool isDirectory)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            return GetWindowsOwner(fullPath, isDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or IdentityNotMappedException or InvalidOperationException)
        {
            return null;
        }
    }

    private static bool IsHidden(FileSystemInfo info) =>
        info.Name.StartsWith('.') || (info.Attributes & FileAttributes.Hidden) != 0;

    [SupportedOSPlatform("windows")]
    private string? GetWindowsOwner(string fullPath, bool isDirectory)
    {
        var sid = isDirectory
            ? new DirectoryInfo(fullPath).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier))
            : new FileInfo(fullPath).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));

        // SID の取得はファイルごとに必要だが、名前への変換（ドメインコントローラーへの問い合わせ）はキャッシュする。
        return sid is SecurityIdentifier identifier ? _ownerNames.Resolve(identifier.Value) : null;
    }

    /// <summary>SID をアカウント名へ変換する。対応するアカウントがない（削除済みなど）場合は null（キャッシュされる）。</summary>
    private static string? TranslateSid(string sid)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            return new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value;
        }
        catch (IdentityNotMappedException)
        {
            return null;
        }
    }
}
