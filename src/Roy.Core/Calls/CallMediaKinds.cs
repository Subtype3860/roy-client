namespace Roy.Core.Calls;

/// <summary>
/// Вид медиа в звонке 1:1 (§5.10, CA-01): видеозвонок или звонок только со звуком.
/// Вид передаётся в предложении и в ответе: вызываемый может ответить «только звук».
/// </summary>
public static class CallMediaKinds
{
    /// <summary>Звонок с видео.</summary>
    public const string Video = "video";

    /// <summary>Звонок только со звуком.</summary>
    public const string Audio = "audio";

    /// <summary>Все допустимые виды медиа.</summary>
    public static readonly IReadOnlyList<string> All = [Video, Audio];

    /// <summary>Допустим ли вид медиа: только video или audio.</summary>
    public static bool IsValid(string? kind)
    {
        var value = (kind ?? string.Empty).Trim().ToLowerInvariant();
        return value == Video || value == Audio;
    }

    /// <summary>Приводит вид медиа к каноническому виду; неизвестный — звук.</summary>
    public static string Normalize(string? kind)
    {
        var value = (kind ?? string.Empty).Trim().ToLowerInvariant();
        return value == Video ? Video : Audio;
    }

    /// <summary>Есть ли в звонке видео.</summary>
    public static bool HasVideo(string? kind)
        => string.Equals(Normalize(kind), Video, StringComparison.Ordinal);
}
