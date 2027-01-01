namespace Roy.Core.Media;

/// <summary>Целевые платформы приложения (§10.1, §12.3).</summary>
public enum RoyPlatform
{
    /// <summary>Windows 11 x64.</summary>
    Windows,

    /// <summary>Linux x86_64.</summary>
    Linux,

    /// <summary>macOS Apple Silicon.</summary>
    MacOs,

    /// <summary>Android.</summary>
    Android,

    /// <summary>iOS 16 и новее.</summary>
    Ios,
}

/// <summary>Строка матрицы «кодек × платформа» (AC-23).</summary>
/// <param name="Platform">Целевая платформа.</param>
/// <param name="Codec">Кодек: vp9, opus или av1.</param>
/// <param name="CanPublish">Можно ли публиковать файлы в этом кодеке на платформе.</param>
/// <param name="CanPlayback">Можно ли воспроизводить этот кодек встроенным плеером.</param>
/// <param name="Note">Пояснение для документации и журнала.</param>
public sealed record CodecSupport(
    RoyPlatform Platform,
    string Codec,
    bool CanPublish,
    bool CanPlayback,
    string Note);

/// <summary>
/// Матрица «кодек × платформа» (AC-23, §5.7): что можно публиковать и воспроизводить
/// на каждой целевой ОС.
///
/// Правила матрицы:
///   * базовый профиль публикации — VP9 и Opus: обязателен на всех P0-ОС (§5.7, MD-15);
///   * публикуемый кодек должен поддерживаться на всех P0-ОС, иначе файл не увидят
///     часть подписчиков: для публикации берётся пересечение строк матрицы;
///   * AV1 выключен до подтверждения проверкой на всех P0-ОС. До подтверждения
///     публикация AV1 отклоняется с предложением VP9 (AC-23).
/// </summary>
public static class CodecMatrix
{
    /// <summary>
    /// Подтверждена ли матрица «кодек × платформа» для AV1 (AC-23). Пока нет —
    /// AV1 выключен, и публикация в AV1 отклоняется.
    /// </summary>
    public const bool Av1Confirmed = false;

    /// <summary>Целевые платформы: на них считается пересечение для публикации.</summary>
    public static readonly IReadOnlyList<RoyPlatform> Platforms =
    [
        RoyPlatform.Windows,
        RoyPlatform.Linux,
        RoyPlatform.MacOs,
        RoyPlatform.Android,
        RoyPlatform.Ios,
    ];

    /// <summary>
    /// Платформы, на которых AV1 подтверждён проверкой. Пусто, пока
    /// <see cref="Av1Confirmed"/> не подтверждена: после подтверждения сюда попадают
    /// только реально проверенные ОС, и AV1 разрешается лишь на них (AC-23).
    /// </summary>
    public static readonly IReadOnlyList<RoyPlatform> Av1ConfirmedPlatforms = [];

    /// <summary>Строки матрицы: по одной на каждую пару «платформа × кодек».</summary>
    public static IReadOnlyList<CodecSupport> Entries { get; } = Build();

    /// <summary>Разрешена ли публикация в этом кодеке на платформе.</summary>
    public static bool CanPublishOn(RoyPlatform platform, string? codec)
        => Find(platform, codec) is { CanPublish: true };

    /// <summary>Поддерживается ли кодек встроенным плеером на платформе.</summary>
    public static bool CanPlaybackOn(RoyPlatform platform, string? codec)
        => Find(platform, codec) is { CanPlayback: true };

    /// <summary>
    /// Кодек, разрешённый для публикации: поддерживается на всех P0-ОС.
    /// Один неподтверждённый кодек закрывает публикацию целиком.
    /// </summary>
    public static bool IsPublishable(string? codec)
    {
        if (string.IsNullOrWhiteSpace(codec))
        {
            return false;
        }

        foreach (var platform in Platforms)
        {
            if (!CanPublishOn(platform, codec))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Причина отказа в публикации: короткая причина для интерфейса.
    /// null — кодек публикуется.
    /// </summary>
    public static string? RejectionReason(string? codec, bool video = true)
    {
        var value = Normalize(codec);
        if (IsPublishable(value))
        {
            return null;
        }

        if (string.Equals(value, MediaCodecs.VideoAv1, StringComparison.Ordinal))
        {
            return "Видеокодек AV1 отключён до подтверждения матрицы «кодек × платформа» (AC-23): "
                + "опубликуйте ролик в VP9.";
        }

        return video
            ? $"Видеокодек {codec} не входит в базовый профиль публикации: обязателен VP9 (§5.7)."
            : $"Аудиокодек {codec} не входит в базовый профиль публикации: обязателен Opus (§5.7).";
    }

    /// <summary>
    /// Причина отказа в исходнике: кодек не читается встроенным декодером
    /// либо отключён до подтверждения матрицы (AC-23).
    /// </summary>
    public static string? SourceRejectionReason(string? codec)
    {
        var value = Normalize(codec);
        if (IsPublishable(value))
        {
            return null;
        }

        if (string.Equals(value, MediaCodecs.VideoAv1, StringComparison.Ordinal))
        {
            return "Видеокодек AV1 отключён до подтверждения матрицы «кодек × платформа» (AC-23) "
                + "и встроенным декодером не читается: выберите ролик в VP9.";
        }

        return $"Видеокодек {codec} встроенным декодером не читается: поддерживается только VP9 в WebM.";
    }

    /// <summary>Приводит кодек к виду матрицы: vp9, opus, av1.</summary>
    public static string Normalize(string? codec)
        => (codec ?? string.Empty).Trim().Trim('"').ToLowerInvariant();

    private static CodecSupport? Find(RoyPlatform platform, string? codec)
    {
        var value = Normalize(codec);
        foreach (var entry in Entries)
        {
            if (entry.Platform == platform && string.Equals(entry.Codec, value, StringComparison.Ordinal))
            {
                return entry;
            }
        }

        return null;
    }

    private static IReadOnlyList<CodecSupport> Build()
    {
        var entries = new List<CodecSupport>();

        foreach (var platform in Platforms)
        {
            entries.Add(new CodecSupport(
                platform,
                MediaCodecs.VideoVp9,
                true,
                true,
                "Базовый профиль публикации: VP9 обязателен (§5.7, MD-15)."));

            entries.Add(new CodecSupport(
                platform,
                MediaCodecs.AudioOpus,
                true,
                true,
                "Базовый профиль звука: Opus обязателен (§5.7, MD-15)."));

            var av1Publish = Av1Confirmed && Av1ConfirmedPlatforms.Contains(platform);
            entries.Add(new CodecSupport(
                platform,
                MediaCodecs.VideoAv1,
                av1Publish,
                false,
                av1Publish
                    ? "Подтверждено проверкой на этой ОС."
                    : "До подтверждения матрицы AV1 выключен (AC-23)."));
        }

        return entries;
    }
}
