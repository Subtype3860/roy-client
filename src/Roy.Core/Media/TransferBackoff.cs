namespace Roy.Core.Media;

/// <summary>
/// Пауза между попытками получить кусок (§10.1): пока передача идёт, ждать нечего,
/// а когда сеть молчит, пауза растёт, чтобы не пустеть впустую.
/// </summary>
public static class TransferBackoff
{
    /// <summary>Наименьшая пауза: передача идёт, ждать нечего.</summary>
    public static readonly TimeSpan MinDelay = TimeSpan.FromMilliseconds(20);

    /// <summary>Наибольшая пауза: сеть молчит, ждать дольше бессмысленно.</summary>
    public static readonly TimeSpan MaxDelay = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// Следующая пауза: при передаче — минимальная, при молчании сети — вдвое
    /// больше предыдущей, но не больше максимальной.
    /// </summary>
    public static TimeSpan Next(TimeSpan current, bool progressed)
    {
        if (progressed)
        {
            return MinDelay;
        }

        var next = TimeSpan.FromMilliseconds(current.TotalMilliseconds * 2);
        return next > MaxDelay ? MaxDelay : next;
    }
}
