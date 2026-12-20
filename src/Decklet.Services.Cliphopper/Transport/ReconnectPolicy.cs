namespace Decklet.Services.Cliphopper.Transport;

/// <summary>
/// 重连退避策略：失败序列 1s → 2s → 4s → 8s → … 封顶 maxDelaySec；成功连接后清零。
/// </summary>
public sealed class ReconnectPolicy
{
    private readonly int _maxDelaySec;
    private int _consecutiveFailures;

    public ReconnectPolicy(int maxDelaySec = 60)
    {
        _maxDelaySec = Math.Max(1, maxDelaySec);
    }

    /// <summary>下一次重连前的等待秒数；首次失败为 1。</summary>
    public int NextDelaySeconds()
    {
        int failures = Interlocked.Increment(ref _consecutiveFailures);
        int delay = Math.Min(1 << Math.Min(failures - 1, 20), _maxDelaySec);
        // ±20% 抖动，避免两侧设备同步重连造成的"对撞"。
        int jitter = Random.Shared.Next(delay / 5 + 1);
        return Math.Max(1, delay + jitter - delay / 10);
    }

    public void Reset() => Interlocked.Exchange(ref _consecutiveFailures, 0);

    public int ConsecutiveFailures => Volatile.Read(ref _consecutiveFailures);
}
