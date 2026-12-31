using Roy.Application.Abstractions;

namespace Roy.Infrastructure.Time;

/// <summary>
/// Системное время для подписей и монотонное для receivedAt (§5.4): монотонная шкала не сдвигается
/// при коррекции часов пользователем, поэтому «подозрительное время» не ломается.
/// </summary>
public sealed class SystemClock : IClock
{
    private readonly DateTimeOffset _monotonicOrigin = DateTimeOffset.UtcNow;
    private readonly long _stopwatchTicks = System.Diagnostics.Stopwatch.GetTimestamp();
    private static readonly double TicksToMilliseconds = 1000.0 / System.Diagnostics.Stopwatch.Frequency;

    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;

    public DateTimeOffset MonotonicUtcNow => _monotonicOrigin.AddMilliseconds(
        (System.Diagnostics.Stopwatch.GetTimestamp() - _stopwatchTicks) * TicksToMilliseconds);
}