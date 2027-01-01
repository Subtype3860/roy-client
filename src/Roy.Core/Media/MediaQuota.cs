namespace Roy.Core.Media;

/// <summary>Вид медиаобъекта: задаёт порядок вытеснения при нехватке места (§5.7, MD-05).</summary>
public enum MediaKind
{
    /// <summary>Фото WebP: вытесняется после видео.</summary>
    Photo,

    /// <summary>Видео WebM: вытесняется первым как более тяжёлое.</summary>
    Video,
}

/// <summary>
/// Запись медиакэша: объём на диске, прогресс, отданные байты и последнее обращение.
/// Основа политики квоты (§5.7) и статистики «Хранилища» (MD-11).
/// </summary>
public sealed record MediaCacheEntry(
    string MediaId,
    MediaKind Kind,
    long SizeBytes,
    long BytesReceived,
    long BytesTotal,
    long BytesUploaded,
    DateTimeOffset LastAccessUtc,
    bool Active,
    string ChannelId = "")
{
    /// <summary>Канал-источник: нужен, чтобы удалить файлы заблокированного канала (MD-12).</summary>
    public string ChannelId { get; init; } = ChannelId;

    /// <summary>
    /// Длина куска раздачи: по ней кусок вырезается из собранного файла.
    /// Ноль — запись без раздачи (обложка, служебный файл).
    /// </summary>
    public int PieceLength { get; init; }
    /// <summary>Файл получен целиком.</summary>
    public bool IsComplete => BytesTotal > 0 && BytesReceived >= BytesTotal;

    /// <summary>Доля готовности файла, 0…1.</summary>
    public double Progress => BytesTotal <= 0 ? 0d : Math.Clamp((double)BytesReceived / BytesTotal, 0d, 1d);

    /// <summary>Скорость отдачи не измеряется поминутно: в статистике показывается объём.</summary>
    public string KindLabel => Kind == MediaKind.Video ? "видео" : "фото";
}

/// <summary>
/// Квота хранилища: лимит пользователя, резерв свободного места и предел лимита (MD-04, MD-05).
/// </summary>
public sealed record StorageQuota(long LimitBytes, long DeviceCapacityBytes, long FreeDeviceBytes)
{
    /// <summary>Гибибайт.</summary>
    public const long Gibibyte = 1024L * 1024 * 1024;

    /// <summary>Лимит по умолчанию, 8 ГБ (MD-04).</summary>
    public const long DefaultLimitBytes = 8 * Gibibyte;

    /// <summary>Верхняя граница лимита, 64 ГБ (MD-04).</summary>
    public const long MaxLimitBytes = 64 * Gibibyte;

    /// <summary>Минимальный резерв свободного места, 2 ГБ (MD-05).</summary>
    public const long ReserveFloorBytes = 2 * Gibibyte;

    /// <summary>Доля ёмкости хранилища в резерве, 5 % (MD-04, MD-05).</summary>
    public const double ReserveShare = 0.05;

    /// <summary>Резерв свободного места: max(2 ГБ, 5 % ёмкости) (MD-04).</summary>
    public long ReserveBytes => Math.Max(ReserveFloorBytes, (long)(DeviceCapacityBytes * ReserveShare));

    /// <summary>Предел лимита: не больше половины ёмкости и не больше 64 ГБ (MD-04).</summary>
    public long MaxAllowedLimitBytes => DeviceCapacityBytes <= 0
        ? MaxLimitBytes
        : Math.Min(MaxLimitBytes, (long)(DeviceCapacityBytes * 0.5));

    /// <summary>Лимит с учётом ограничений: 0…max(50 % ёмкости, 64 ГБ).</summary>
    public long EffectiveLimitBytes => Math.Clamp(LimitBytes, 0, MaxAllowedLimitBytes);

    /// <summary>Превышен ли лимит кэша.</summary>
    public bool IsOverQuota(long usedBytes) => usedBytes > EffectiveLimitBytes;

    /// <summary>Мало свободного места на устройстве.</summary>
    public bool IsBelowReserve => DeviceCapacityBytes > 0 && FreeDeviceBytes < ReserveBytes;
}

/// <summary>План вытеснения: что и в каком порядке освобождать (MD-05).</summary>
public sealed record EvictionPlan(IReadOnlyList<MediaCacheEntry> Victims, long BytesFreed, long UsedBytesAfter)
{
    public bool HasVictims => Victims.Count > 0;
}

/// <summary>
/// Политика квоты и вытеснения (§5.7, MD-05): сначала неактивные старые видео,
/// затем старые фото; активный просмотр и активная загрузка не вытесняются.
/// </summary>
public static class MediaQuotaPolicy
{
    /// <summary>
    /// Подбирает записи под вытеснение. <paramref name="incomingBytes"/> — размер файла,
    /// который скоро ляжет в кэш: он тоже должен уместиться в лимит.
    /// </summary>
    public static EvictionPlan PlanEviction(
        IReadOnlyList<MediaCacheEntry> entries,
        StorageQuota quota,
        long usedBytes,
        long incomingBytes = 0)
    {
        var limit = quota.EffectiveLimitBytes;

        // Места нужно не меньше, чем превышение лимита и нехватка резерва.
        var byLimit = Math.Max(0, usedBytes + incomingBytes - limit);
        var byReserve = Math.Max(0, quota.ReserveBytes - quota.FreeDeviceBytes);
        var needed = Math.Max(byLimit, byReserve);

        if (needed <= 0 || entries.Count == 0)
        {
            return new EvictionPlan([], 0, usedBytes);
        }

        // Видео вытесняется раньше фото; внутри класса — самый старый по последнему обращению.
        var candidates = entries
            .Where(entry => !entry.Active)
            .OrderBy(entry => entry.Kind == MediaKind.Video ? 0 : 1)
            .ThenBy(entry => entry.LastAccessUtc)
            .ToList();

        var victims = new List<MediaCacheEntry>();
        var freed = 0L;

        foreach (var candidate in candidates)
        {
            if (freed >= needed)
            {
                break;
            }

            victims.Add(candidate);
            freed += Math.Max(0, candidate.SizeBytes);
        }

        return new EvictionPlan(victims, freed, Math.Max(0, usedBytes - freed));
    }

    /// <summary>
    /// Разрешена ли передача по текущим условиям сети и питания (MD-06):
    /// без безлимитной сети и без питания от сети передача не идёт.
    /// </summary>
    public static bool IsTransferAllowed(StorageSettings settings, bool unmeteredNetwork, bool onAcPower)
    {
        if (settings.UnmeteredOnly && !unmeteredNetwork)
        {
            return false;
        }

        if (settings.SeedOnCharging && !onAcPower)
        {
            return false;
        }

        return true;
    }
}

/// <summary>Настройки хранилища: лимит и переключатели передач (ST-01, MD-04, MD-06).</summary>
public sealed record StorageSettings(
    long LimitBytes,
    bool AutoDownload,
    bool UnmeteredOnly,
    bool SeedOnCharging);
