using Roy.Application.Abstractions;
using Roy.Core.Media;
using Roy.Platform.Abstractions;

namespace Roy.Application.UseCases;

/// <summary>
/// Снимок состояния хранилища для экрана «Хранилище» (§5.7, MD-11):
/// лимит, занятое и свободное место, резерв, переключатели и список файлов.
/// </summary>
public sealed record StorageReport(
    long LimitBytes,
    long MaxLimitBytes,
    long UsedBytes,
    long FreeDeviceBytes,
    long DeviceCapacityBytes,
    long ReserveBytes,
    StorageSettings Settings,
    IReadOnlyList<MediaCacheEntry> Entries,
    IReadOnlyList<string> Evicted);

/// <summary>
/// Политика хранилища (§5.7): лимит кэша и переключатели пользователя (MD-04, MD-06),
/// вытеснение по правилам §5.7 и учёт объёма для экрана «Хранилище» (MD-11).
/// </summary>
public sealed class MediaPolicyEngine
{
    private const string LimitSetting = "storage.limitBytes";
    private const string AutoDownloadSetting = "storage.autoDownload";
    private const string UnmeteredSetting = "storage.unmeteredOnly";
    private const string SeedOnChargingSetting = "storage.seedOnCharging";

    private readonly IMediaCache _cache;
    private readonly ILocalStore _store;
    private readonly IDeviceStorage _storage;
    private readonly INetworkConditions _network;
    private readonly IPowerConditions _power;

    /// <summary>Рой раздачи: вытесненный файл перестаёт сидироваться (§5.7, MD-05).</summary>
    private readonly ITorrentSwarm? _swarm;

    private StorageSettings? _settings;

    public MediaPolicyEngine(
        IMediaCache cache,
        ILocalStore store,
        IDeviceStorage storage,
        INetworkConditions network,
        IPowerConditions power,
        ITorrentSwarm? swarm = null)
    {
        _cache = cache;
        _store = store;
        _storage = storage;
        _network = network;
        _power = power;
        _swarm = swarm;
    }

    /// <summary>Текущие настройки хранилища; при первом обращении читаются из базы.</summary>
    public async Task<StorageSettings> GetSettingsAsync(CancellationToken cancellationToken = default)
    {
        if (_settings is not null)
        {
            return _settings;
        }

        var quota = new StorageQuota(0, _storage.TotalBytes, _storage.FreeBytes);
        var defaultLimit = Math.Min(StorageQuota.DefaultLimitBytes, quota.MaxAllowedLimitBytes);

        var rawLimit = await _store.GetSettingAsync(LimitSetting, cancellationToken).ConfigureAwait(false);
        var limit = long.TryParse(rawLimit, out var parsed) ? parsed : defaultLimit;

        _settings = new StorageSettings(
            Math.Clamp(limit, 0, quota.MaxAllowedLimitBytes),
            await ReadSwitchAsync(AutoDownloadSetting, true, cancellationToken).ConfigureAwait(false),
            await ReadSwitchAsync(UnmeteredSetting, true, cancellationToken).ConfigureAwait(false),
            await ReadSwitchAsync(SeedOnChargingSetting, true, cancellationToken).ConfigureAwait(false));

        return _settings;
    }

    /// <summary>Новый лимит кэша. Значение ограничивается половиной ёмкости и 64 ГБ (MD-04).</summary>
    public async Task SetLimitAsync(long bytes, CancellationToken cancellationToken = default)
    {
        var quota = new StorageQuota(0, _storage.TotalBytes, _storage.FreeBytes);
        var limit = Math.Clamp(bytes, 0, quota.MaxAllowedLimitBytes);

        await _store.SetSettingAsync(LimitSetting, limit.ToString(), cancellationToken).ConfigureAwait(false);
        var settings = await GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        _settings = settings with { LimitBytes = limit };
    }

    /// <summary>Переключатель «Скачивать автоматически» (MD-06).</summary>
    public async Task SetAutoDownloadAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        await _store.SetSettingAsync(AutoDownloadSetting, Bool(enabled), cancellationToken).ConfigureAwait(false);
        var settings = await GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        _settings = settings with { AutoDownload = enabled };
    }

    /// <summary>Переключатель «Только по Wi‑Fi / безлимитной сети» (MD-06).</summary>
    public async Task SetUnmeteredOnlyAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        await _store.SetSettingAsync(UnmeteredSetting, Bool(enabled), cancellationToken).ConfigureAwait(false);
        var settings = await GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        _settings = settings with { UnmeteredOnly = enabled };
    }

    /// <summary>Переключатель «Раздавать на зарядке» (на ПК — питание от сети) (MD-06).</summary>
    public async Task SetSeedOnChargingAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        await _store.SetSettingAsync(SeedOnChargingSetting, Bool(enabled), cancellationToken).ConfigureAwait(false);
        var settings = await GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        _settings = settings with { SeedOnCharging = enabled };
    }

    /// <summary>Снимок состояния хранилища для интерфейса (MD-11).</summary>
    public async Task<StorageReport> GetReportAsync(CancellationToken cancellationToken = default)
    {
        var settings = await GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        var quota = new StorageQuota(settings.LimitBytes, _storage.TotalBytes, _storage.FreeBytes);

        return new StorageReport(
            quota.EffectiveLimitBytes,
            quota.MaxAllowedLimitBytes,
            _cache.UsedBytes,
            quota.FreeDeviceBytes,
            quota.DeviceCapacityBytes,
            quota.ReserveBytes,
            settings,
            _cache.ListEntries(),
            []);
    }

    /// <summary>
    /// Приводит кэш к лимиту: вытесняет неактивные старые видео, затем старые фото.
    /// Активный просмотр и активная загрузка не вытесняются (MD-05, AC-05).
    /// Возвращает отчёт с перечнем удалённых записей.
    /// </summary>
    public async Task<StorageReport> ApplyQuotaAsync(long incomingBytes = 0, CancellationToken cancellationToken = default)
    {
        var settings = await GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        var quota = new StorageQuota(settings.LimitBytes, _storage.TotalBytes, _storage.FreeBytes);
        var entries = _cache.ListEntries();
        var used = _cache.UsedBytes;

        var plan = MediaQuotaPolicy.PlanEviction(entries, quota, used, incomingBytes);
        var evicted = new List<string>();

        foreach (var victim in plan.Victims)
        {
            if (_cache.Remove(victim.MediaId))
            {
                evicted.Add(victim.MediaId);

                // Раздача вытесненного файла прекращается: сидируется только то,
                // что реально сохранено (§5.7, MD-05).
                if (_swarm is not null)
                {
                    await _swarm.ReleaseAsync(victim.MediaId, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        var report = await GetReportAsync(cancellationToken).ConfigureAwait(false);
        return report with { Evicted = evicted };
    }

    /// <summary>Объём скачанных файлов канала на устройстве, байт.</summary>
    public long GetChannelBytes(string channelId)
        => _cache.ListEntries()
            .Where(entry => string.Equals(entry.ChannelId, channelId, StringComparison.Ordinal))
            .Sum(entry => entry.SizeBytes);

    /// <summary>
    /// Удаляет все скачанные файлы канала: раздача прекращается, место освобождается
    /// (MD-12, AC-11). Возвращает освобождённый объём.
    /// </summary>
    public async Task<long> RemoveChannelFilesAsync(string channelId, CancellationToken cancellationToken = default)
    {
        var entries = _cache.ListEntries()
            .Where(entry => string.Equals(entry.ChannelId, channelId, StringComparison.Ordinal))
            .ToList();

        var freed = _cache.RemoveChannel(channelId);

        // Раздача файлов канала прекращается вместе с их удалением (MD-12).
        if (_swarm is not null)
        {
            foreach (var entry in entries)
            {
                await _swarm.ReleaseAsync(entry.MediaId, cancellationToken).ConfigureAwait(false);
            }
        }

        return freed;
    }

    /// <summary>
    /// Разрешена ли передача по текущим условиям сети и питания (MD-06).
    /// null — передача разрешена, иначе — понятная причина приостановки.
    /// </summary>
    public async Task<string?> GetTransferBlockReasonAsync(CancellationToken cancellationToken = default)
    {
        var settings = await GetSettingsAsync(cancellationToken).ConfigureAwait(false);

        if (settings.UnmeteredOnly && !_network.IsUnmetered)
        {
            return _network.IsConnected
                ? "Передачи приостановлены: сеть тарифицируется, включён режим «только по Wi‑Fi»."
                : "Передачи приостановлены: нет сети.";
        }

        if (settings.SeedOnCharging && !_power.IsOnAcPower)
        {
            return "Передачи приостановлены: питание не от сети, включён режим «раздавать на зарядке».";
        }

        return null;
    }

    private async Task<bool> ReadSwitchAsync(string key, bool defaultValue, CancellationToken cancellationToken)
    {
        var raw = await _store.GetSettingAsync(key, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return defaultValue;
        }

        return raw switch
        {
            "1" or "true" or "True" => true,
            "0" or "false" or "False" => false,
            _ => defaultValue,
        };
    }

    private static string Bool(bool value) => value ? "1" : "0";
}
