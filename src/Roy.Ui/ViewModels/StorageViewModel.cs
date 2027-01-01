using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Media;

namespace Roy.Ui.ViewModels;

/// <summary>Файл в кэше: объём, прогресс и состояние раздачи (MD-11).</summary>
public sealed partial class StorageFileItem : ViewModelBase
{
    public StorageFileItem(string mediaId, string title, string kind, string size, string progress, string state)
    {
        MediaId = mediaId;
        Title = title;
        Kind = kind;
        Size = size;
        Progress = progress;
        State = state;
    }

    /// <summary>Идентификатор медиаобъекта.</summary>
    public string MediaId { get; }

    /// <summary>Название: для медиа — идентификатор, для постов — заголовок.</summary>
    public string Title { get; }

    /// <summary>Вид: видео или фото.</summary>
    public string Kind { get; }

    /// <summary>Объём на диске.</summary>
    public string Size { get; }

    /// <summary>Прогресс загрузки в процентах.</summary>
    public string Progress { get; }

    /// <summary>Состояние: раздаётся, скачивается или готово.</summary>
    public string State { get; }
}

/// <summary>
/// Экран «Хранилище» (§9.4, экран 05): лимит кэша, занятое и свободное место,
/// переключатели передач и последние файлы на устройстве (ST-01, MD-04, MD-11).
/// </summary>
public sealed partial class StorageViewModel : ViewModelBase
{
    private readonly MediaPolicyEngine _policy;
    private readonly IMediaCache _cache;

    public StorageViewModel(MediaPolicyEngine policy, IMediaCache cache)
    {
        _policy = policy;
        _cache = cache;
    }

    /// <summary>Файлы, последние по обращению.</summary>
    public ObservableCollection<StorageFileItem> Files { get; } = [];

    [ObservableProperty]
    private string _occupiedText = "—";

    [ObservableProperty]
    private string _freeText = "—";

    [ObservableProperty]
    private string _limitText = "—";

    [ObservableProperty]
    private string _reserveText = "—";

    [ObservableProperty]
    private string _maxLimitText = "—";

    [ObservableProperty]
    private string _deviceText = "—";

    /// <summary>Резерв свободного места: max(2 ГБ, 5 % ёмкости) (MD-05).</summary>
    [ObservableProperty]
    private string _reserveLine = "—";

    [ObservableProperty]
    private string _statusText = "Хранилище";

    [ObservableProperty]
    private string _errorText = string.Empty;

    /// <summary>Лимит в гигабайтах — значение ползунка.</summary>
    [ObservableProperty]
    private double _limitGigabytes = 8;

    /// <summary>Верхняя граница ползунка, ГБ.</summary>
    [ObservableProperty]
    private double _maxLimitGigabytes = 8;

    [ObservableProperty]
    private bool _autoDownload = true;

    [ObservableProperty]
    private bool _unmeteredOnly = true;

    [ObservableProperty]
    private bool _seedOnCharging = true;

    /// <summary>Причина приостановки передач, если она есть (MD-06).</summary>
    [ObservableProperty]
    private string _transferNotice = string.Empty;

    /// <summary>Идёт ли раздача: кэш наполнен и передачи разрешены.</summary>
    [ObservableProperty]
    private bool _seeding;

    /// <summary>Обновляет показатели хранилища (MD-11).</summary>
    [RelayCommand]
    public async Task RefreshAsync()
    {
        try
        {
            var report = await _policy.GetReportAsync().ConfigureAwait(true);
            var blockReason = await _policy.GetTransferBlockReasonAsync().ConfigureAwait(true);

            OccupiedText = Format(report.UsedBytes);
            FreeText = Format(report.FreeDeviceBytes);
            LimitText = Format(report.LimitBytes);
            ReserveText = Format(report.ReserveBytes);
            MaxLimitText = Format(report.MaxLimitBytes);
            DeviceText = report.DeviceCapacityBytes > 0
                ? $"Объём накопителя: {Format(report.DeviceCapacityBytes)}"
                : "объём накопителя неизвестен";
            ReserveLine = $"Резерв свободного места: {Format(report.ReserveBytes)}";

            LimitGigabytes = report.LimitBytes / (double)StorageQuota.Gibibyte;
            MaxLimitGigabytes = Math.Max(1, report.MaxLimitBytes / (double)StorageQuota.Gibibyte);

            AutoDownload = report.Settings.AutoDownload;
            UnmeteredOnly = report.Settings.UnmeteredOnly;
            SeedOnCharging = report.Settings.SeedOnCharging;

            TransferNotice = blockReason ?? "Передачи разрешены: безлимитная сеть и питание от сети.";
            Seeding = blockReason is null && report.UsedBytes > 0;

            Files.Clear();
            foreach (var entry in report.Entries.OrderByDescending(item => item.LastAccessUtc))
            {
                Files.Add(ToItem(entry));
            }

            StatusText = report.UsedBytes > report.LimitBytes
                ? "Занято больше лимита: часть файлов будет вытеснена."
                : $"Занято {Format(report.UsedBytes)} при лимите {Format(report.LimitBytes)}.";
            ErrorText = string.Empty;
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось обновить хранилище: " + ex.Message;
        }
    }

    /// <summary>Применяет новый лимит кэша и сразу приводит кэш к нему (MD-04, MD-05).</summary>
    [RelayCommand]
    public async Task ApplyLimitAsync()
    {
        try
        {
            var bytes = (long)Math.Round(LimitGigabytes * StorageQuota.Gibibyte);
            await _policy.SetLimitAsync(bytes).ConfigureAwait(true);
            var report = await _policy.ApplyQuotaAsync().ConfigureAwait(true);

            ErrorText = report.Evicted.Count > 0
                ? $"Освобождено под лимит: удалено файлов — {report.Evicted.Count}."
                : "Лимит применён: освобождать нечего.";
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось применить лимит: " + ex.Message;
        }

        await RefreshAsync().ConfigureAwait(true);
    }

    /// <summary>Переключатель «Скачивать автоматически» (MD-06).</summary>
    [RelayCommand]
    public async Task SetAutoDownloadAsync()
    {
        await _policy.SetAutoDownloadAsync(AutoDownload).ConfigureAwait(true);
        await RefreshAsync().ConfigureAwait(true);
    }

    /// <summary>Переключатель «Только по Wi‑Fi / безлимитной сети» (MD-06).</summary>
    [RelayCommand]
    public async Task SetUnmeteredOnlyAsync()
    {
        await _policy.SetUnmeteredOnlyAsync(UnmeteredOnly).ConfigureAwait(true);
        await RefreshAsync().ConfigureAwait(true);
    }

    /// <summary>Переключатель «Раздавать на зарядке» (MD-06).</summary>
    [RelayCommand]
    public async Task SetSeedOnChargingAsync()
    {
        await _policy.SetSeedOnChargingAsync(SeedOnCharging).ConfigureAwait(true);
        await RefreshAsync().ConfigureAwait(true);
    }

    /// <summary>Удаление файла из кэша: данные стираются, раздача прекращается (MD-05, MD-12).</summary>
    [RelayCommand]
    public async Task RemoveFileAsync(StorageFileItem? item)
    {
        if (item is null)
        {
            return;
        }

        _cache.Remove(item.MediaId);
        await RefreshAsync().ConfigureAwait(true);
    }

    private static StorageFileItem ToItem(MediaCacheEntry entry)
    {
        var state = entry.Active
            ? "активный просмотр"
            : entry.IsComplete
                ? "готово"
                : $"скачивается {entry.Progress * 100:0}%";

        var title = entry.MediaId;
        if (entry.MediaId.Length > 28)
        {
            title = entry.MediaId[..28] + "…";
        }

        return new StorageFileItem(
            entry.MediaId,
            title,
            entry.KindLabel,
            Format(entry.SizeBytes),
            entry.IsComplete ? "100%" : $"{entry.Progress * 100:0}%",
            state);
    }

    /// <summary>Человекочитаемый объём: байты, КБ, МБ, ГБ.</summary>
    internal static string Format(long bytes)
    {
        if (bytes < 1024)
        {
            return bytes + " Б";
        }

        if (bytes < 1024 * 1024)
        {
            return (bytes / 1024d).ToString("0.#") + " КБ";
        }

        if (bytes < 1024L * 1024 * 1024)
        {
            return (bytes / (1024d * 1024)).ToString("0.#") + " МБ";
        }

        return (bytes / (1024d * 1024 * 1024)).ToString("0.##") + " ГБ";
    }
}
