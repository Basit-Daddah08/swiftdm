using System.Diagnostics;

namespace SwiftDM.Core;

/// <summary>
/// Starvation-free reservation token-bucket rate limiter shared across all active
/// download segments. Guarantees smooth, exact aggregate throughput even with 32
/// concurrent connections and supports instant live toggling.
/// </summary>
public sealed class TokenBucketRateLimiter
{
    private readonly object _sync = new();
    private double _availableTokens;
    private long _lastTimestamp = Stopwatch.GetTimestamp();
    private bool _enabled;
    private long _bytesPerSecond = 1L * 1024 * 1024;

    public void Configure(bool enabled, long bytesPerSecond)
    {
        lock (_sync)
        {
            _enabled = enabled;
            _bytesPerSecond = Math.Max(16 * 1024, bytesPerSecond);
            _availableTokens = Math.Min(_availableTokens, _bytesPerSecond * 0.15);
            _lastTimestamp = Stopwatch.GetTimestamp();
        }
    }

    public async ValueTask WaitForBytesAsync(int byteCount, CancellationToken ct)
    {
        if (byteCount <= 0) return;

        while (true)
        {
            int delayMs = 0;
            bool reserved = false;

            lock (_sync)
            {
                if (!_enabled)
                    return;

                var now = Stopwatch.GetTimestamp();
                var elapsedSec = (double)(now - _lastTimestamp) / Stopwatch.Frequency;
                _lastTimestamp = now;

                // Small burst window (150ms) for snappy bandwidth control
                var maxBurst = Math.Max(32_768.0, _bytesPerSecond * 0.15);
                _availableTokens = Math.Min(maxBurst, _availableTokens + elapsedSec * _bytesPerSecond);

                // If debt is already too deep (> 250ms queued), wait before reserving so cancellations stay clean
                var maxDebt = -(_bytesPerSecond * 0.25);
                if (_availableTokens < maxDebt)
                {
                    var excessDebt = maxDebt - _availableTokens;
                    delayMs = Math.Clamp((int)Math.Ceiling(excessDebt / _bytesPerSecond * 1000.0), 10, 200);
                }
                else
                {
                    _availableTokens -= byteCount;
                    reserved = true;
                    if (_availableTokens < 0)
                    {
                        delayMs = Math.Clamp((int)Math.Ceiling((-_availableTokens) / _bytesPerSecond * 1000.0), 1, 2000);
                    }
                }
            }

            if (delayMs > 0)
            {
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
            }

            if (reserved)
                return;
        }
    }
}
