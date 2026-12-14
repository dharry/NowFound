using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NowFound.Application.Logging;
using NowFound.Domain.Entities;
using NowFound.Infrastructure.Data;

namespace NowFound.Infrastructure.Logging;

/// <summary>
/// System.Threading.Channels.Channel を用いた操作ログのインメモリバッファキュー。
/// ログ追加時は非ブロッキングでキューに格納し、バックグラウンドまたは明示的な要求時に
/// OperationLogDbContext へのバッチ書き込み（INSERT）を実行する。
/// </summary>
public sealed class OperationLogQueue : IOperationLogQueue
{
    public const int DefaultCapacity = 10_000;
    public const int BatchSize = 100;

    private readonly Channel<OperationLog> _channel;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<OperationLogQueue> _logger;
    private readonly SemaphoreSlim _flushLock = new(1, 1);

    /// <summary>取り出したが、まだ保存できていないバッチ（保存に失敗したときに、次の書き込みで再試行する）。_flushLock の中でだけ触る。</summary>
    private List<OperationLog> _pending = [];

    private long _dropped;
    private long _reportedDropped;

    public OperationLogQueue(
        IServiceScopeFactory scopeFactory,
        ILogger<OperationLogQueue> logger,
        int capacity = DefaultCapacity)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _channel = Channel.CreateBounded<OperationLog>(
            new BoundedChannelOptions(capacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = false,
                SingleWriter = false,
            },
            _ => Interlocked.Increment(ref _dropped));
    }

    /// <summary>未保存の件数（キューにあるものと、保存に失敗して保留中のもの）。</summary>
    public int Count => _channel.Reader.Count + Volatile.Read(ref _pendingCount);

    private int _pendingCount;

    /// <summary>容量超過で、保存されずに捨てられた記録の累計件数。</summary>
    public long DroppedCount => Interlocked.Read(ref _dropped);

    public bool TryEnqueue(OperationLog log)
    {
        return _channel.Writer.TryWrite(log);
    }

    public ValueTask<bool> WaitToReadAsync(CancellationToken ct = default)
    {
        return _channel.Reader.WaitToReadAsync(ct);
    }

    /// <param name="ct">
    /// ロックの待機と、バッチの切れ目での中断にだけ使う。取り出したバッチの保存は、呼び出し元（画面の要求など）が中断されても
    /// 完了させる。中断で他の操作の記録が失われないようにするため。
    /// </param>
    public async Task FlushAsync(CancellationToken ct = default)
    {
        await _flushLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ReportDropped();

            while (true)
            {
                ct.ThrowIfCancellationRequested();

                if (_pending.Count == 0)
                {
                    if (!_channel.Reader.TryRead(out var first))
                    {
                        break;
                    }

                    _pending.Add(first);
                    while (_pending.Count < BatchSize && _channel.Reader.TryRead(out var item))
                    {
                        _pending.Add(item);
                    }

                    Volatile.Write(ref _pendingCount, _pending.Count);
                }

                try
                {
                    await using var scope = _scopeFactory.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<OperationLogDbContext>();
                    db.OperationLogs.AddRange(_pending);
                    await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or IOException or ObjectDisposedException)
                {
                    // 保存できなかったバッチは捨てずに保留し、次の書き込みで再試行する（コミット前の失敗なので重複しない）。
                    _logger.LogError(ex, "操作ログのバッチ書き込みに失敗しました（{Count} 件を保留し、再試行します）", _pending.Count);
                    foreach (var log in _pending)
                    {
                        log.Id = 0;
                    }

                    break;
                }

                _pending = [];
                Volatile.Write(ref _pendingCount, 0);
            }
        }
        finally
        {
            _flushLock.Release();
        }
    }

    private void ReportDropped()
    {
        var dropped = Interlocked.Read(ref _dropped);
        if (dropped > _reportedDropped)
        {
            _logger.LogError(
                "操作ログのキューが満杯のため、{Count} 件の記録を保存できずに破棄しました（累計 {Total} 件）",
                dropped - _reportedDropped, dropped);
            _reportedDropped = dropped;
        }
    }
}
