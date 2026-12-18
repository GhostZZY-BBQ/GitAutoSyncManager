namespace GasM.Core.Sync;

/// <summary>
/// 指数退避策略：第 n 次重试延迟 = base × multiplier^(n-1)，可设上限。
/// 纯逻辑，无副作用，便于测试与引擎复用。
/// </summary>
public sealed class BackoffPolicy
{
    private readonly TimeSpan _baseDelay;
    private readonly double _multiplier;
    private readonly TimeSpan? _maxDelay;

    /// <param name="baseDelay">首次重试延迟。</param>
    /// <param name="maxAttempts">最大尝试次数（含首次）。</param>
    /// <param name="multiplier">退避倍数，默认 2.</param>
    /// <param name="maxDelay">延迟上限；null 表示不封顶。</param>
    public BackoffPolicy(TimeSpan baseDelay, int maxAttempts, double multiplier = 2.0, TimeSpan? maxDelay = null)
    {
        if (baseDelay <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(baseDelay));
        if (maxAttempts < 1) throw new ArgumentOutOfRangeException(nameof(maxAttempts));
        if (multiplier < 1.0) throw new ArgumentOutOfRangeException(nameof(multiplier));
        _baseDelay = baseDelay;
        _multiplier = multiplier;
        _maxDelay = maxDelay;
        MaxAttempts = maxAttempts;
    }

    public int MaxAttempts { get; }

    /// <summary>第 attempt 次（1 起）重试前应等待的时长。</summary>
    public TimeSpan GetDelay(int attempt)
    {
        if (attempt < 1) attempt = 1;
        double seconds = _baseDelay.TotalSeconds * Math.Pow(_multiplier, attempt - 1);
        // 防溢出：超过 double 可表示的秒数时直接取上限
        if (double.IsInfinity(seconds) || seconds > 1e9)
            seconds = 1e9;
        var delay = TimeSpan.FromSeconds(seconds);
        if (_maxDelay.HasValue && delay > _maxDelay.Value)
            delay = _maxDelay.Value;
        return delay;
    }

    /// <summary>已失败 failedAttempts 次后是否仍允许重试。</summary>
    public bool ShouldRetry(int failedAttempts) => failedAttempts < MaxAttempts;
}