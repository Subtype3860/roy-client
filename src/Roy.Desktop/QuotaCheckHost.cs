using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Roy.Application.UseCases;
using Roy.Core.Media;
using Roy.Infrastructure.Media;
using Roy.Infrastructure.Storage;
using Roy.Infrastructure.Sync;
using Roy.Platform.Desktop;

namespace Roy.Desktop;

/// <summary>
/// Живая проверка квоты хранилища и прекращения раздачи удалённого файла
/// (AC-05, MD-05): два узла libp2p на одной машине, лимит кэша — 1 ГБ.
/// Проверяется всё, что требует приёмка: занятое место не выше лимита, резерв
/// свободного места соблюдён, ролик вытесняется раньше фото, активный просмотр
/// и активная загрузка не вытесняются, а удалённый файл больше не раздаётся.
/// </summary>
internal static class QuotaCheckHost
{
    /// <summary>Канал проверки: раздача медиа идёт по нему.</summary>
    private const string Channel = "chan:quota-check";

    /// <summary>Имя фото, переживающего вытеснение: идентификатором раздачи будет инфохэш.</summary>
    private const string PhotoName = "quota-photo.webp";

    /// <summary>Имя ролика, который должен быть вытеснен первым.</summary>
    private const string VideoName = "quota-video.webm";

    /// <summary>Имя файла, переполняющего кэш раздающего.</summary>
    private const string OverflowName = "quota-overflow.webp";

    /// <summary>Имя старого файла на устройстве читателя: неактивный, вытесняется первым.</summary>
    private const string OldName = "quota-old.webp";

    public static async Task<int> RunAsync(QuotaOptions options, CancellationToken cancellationToken = default)
    {
        var watch = Stopwatch.StartNew();
        Directory.CreateDirectory(options.DataDirectory);
        Reset(options.DataDirectory);

        var report = new QuotaCheckReport
        {
            StartedAt = DateTimeOffset.UtcNow,
            Machine = Environment.MachineName,
            LimitBytes = options.LimitBytes,
        };

        await using var transportA = new LibP2pSyncTransport(listenHost: "127.0.0.1");
        await using var transportB = new LibP2pSyncTransport(listenHost: "127.0.0.1");

        await transportA.StartAsync(cancellationToken).ConfigureAwait(false);
        await transportB.StartAsync(cancellationToken).ConfigureAwait(false);

        transportA.AddPeer(transportB.ListenAddress);
        transportB.AddPeer(transportA.ListenAddress);
        transportA.SubscribeChannel(Channel);
        transportB.SubscribeChannel(Channel);

        var cacheA = new FileMediaCache(Path.Combine(options.DataDirectory, "cache-a"));
        var cacheB = new FileMediaCache(Path.Combine(options.DataDirectory, "cache-b"));

        using var storeA = new LiteDbLocalStore(Path.Combine(options.DataDirectory, "a.db"));
        using var storeB = new LiteDbLocalStore(Path.Combine(options.DataDirectory, "b.db"));

        var storage = new DesktopDeviceStorage(options.DataDirectory);

        // Два роя раздачи: узлы проверки не должны мешать друг другу (§4.2).
        using var swarmA = new MonoTorrentSwarm(Path.Combine(options.DataDirectory, "swarm-a"), "127.0.0.1");
        using var swarmB = new MonoTorrentSwarm(Path.Combine(options.DataDirectory, "swarm-b"), "127.0.0.1");

        var policyA = new MediaPolicyEngine(cacheA, storeA, storage, new DesktopNetworkConditions(), new DesktopPowerConditions(), swarmA);
        var policyB = new MediaPolicyEngine(cacheB, storeB, storage, new DesktopNetworkConditions(), new DesktopPowerConditions(), swarmB);

        await ConfigureAsync(policyA, options.LimitBytes, cancellationToken).ConfigureAwait(false);
        await ConfigureAsync(policyB, options.LimitBytes, cancellationToken).ConfigureAwait(false);

        var mediaA = new MediaExchange(cacheA, transportA, swarmA, policyA);
        var mediaB = new MediaExchange(cacheB, transportB, swarmB, policyB);

        // Размеры файлов — от лимита: фото 30 %, ролик 70 %, переполнение 20 %.
        var limit = options.LimitBytes;
        var photoSize = Scale(limit, 0.30);
        var videoSize = Scale(limit, 0.70);
        var overflowSize = Scale(limit, 0.20);
        var oldSize = Scale(limit, 0.20);

        // Содержимое файлов проверки и описания их раздачи: идентификатором
        // записи в кэше становится инфохэш (§4.2).
        var photoContent = Filler(photoSize, 7);
        var videoContent = Filler(videoSize, 13);
        var overflowContent = Filler(overflowSize, 29);
        var oldContent = Filler(oldSize, 31);

        var photoMetainfo = MediaShareDescription.Describe(photoContent, PhotoName);
        var videoMetainfo = MediaShareDescription.Describe(videoContent, VideoName);
        var overflowMetainfo = MediaShareDescription.Describe(overflowContent, OverflowName);
        var oldMetainfo = MediaShareDescription.Describe(oldContent, OldName);

        var photoId = photoMetainfo.Infohash;
        var videoId = videoMetainfo.Infohash;
        var overflowId = overflowMetainfo.Infohash;
        var oldId = oldMetainfo.Infohash;

        // 1. Раздающий публикует фото и ролик: оба помещаются в лимит.
        var photoOffer = await mediaA.ShareAsync(
            Channel,
            photoMetainfo,
            photoContent,
            cancellationToken,
            MediaKind.Photo).ConfigureAwait(false);

        var videoOffer = await mediaA.ShareAsync(
            Channel,
            videoMetainfo,
            videoContent,
            cancellationToken,
            MediaKind.Video).ConfigureAwait(false);

        report.SeederUsedBefore = cacheA.UsedBytes;

        // 2. Пользователь смотрит фото: активный просмотр не вытесняется (MD-05).
        cacheA.SetActive(photoId, true);

        // 3. Публикуется ещё одно фото — кэш переполняется, ролик вытесняется.
        await mediaA.ShareAsync(
            Channel,
            overflowMetainfo,
            overflowContent,
            cancellationToken,
            MediaKind.Photo).ConfigureAwait(false);

        report.SeederUsedAfter = cacheA.UsedBytes;
        report.VideoEvictedFirst = cacheA.FilePath(videoId) is null;
        report.ActivePhotoSurvived = cacheA.FilePath(photoId) is not null;
        report.OverflowPhotoSaved = cacheA.FilePath(overflowId) is not null;

        // 4. На устройстве читателя лежит старый неактивный файл.
        await mediaB.ShareAsync(
            Channel,
            oldMetainfo,
            oldContent,
            cancellationToken,
            MediaKind.Photo).ConfigureAwait(false);

        // 5. Читатель скачивает пережившее вытеснение фото. Пока загрузка идёт,
        // кэш читателя переполняется: старый неактивный файл вытесняется,
        // а активная загрузка — нет (MD-05).
        var fetch = mediaB.FetchAsync(Channel, photoMetainfo, photoOffer.Sha256, cancellationToken);
        var started = await WaitForActiveAsync(cacheB, photoId, fetch, cancellationToken).ConfigureAwait(false);
        report.ActiveDownloadStarted = started;

        if (started)
        {
            // Место под следующий файл: неактивный старый файл вытесняется первым.
            var incoming = Math.Max(0, limit - cacheB.UsedBytes + Scale(limit, 0.10));
            var overflow = await policyB.ApplyQuotaAsync(incoming, cancellationToken).ConfigureAwait(false);

            report.ReaderEvicted = string.Join(", ", overflow.Evicted);
            report.OldFileEvicted = overflow.Evicted.Contains(oldId, StringComparer.Ordinal);

            // Запись активной загрузки не вытесняется: сам файл попадает в кэш
            // после проверки, поэтому проверяется запись, а не файл (MD-05).
            report.ActiveDownloadSurvived = cacheB.ListEntries().Any(entry => entry.MediaId == photoId);
        }

        MediaFetchResult fetched;
        try
        {
            fetched = await fetch.WaitAsync(TimeSpan.FromMilliseconds(options.TimeoutMs), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            report.Error = "Файл не скачался за отведённое время.";
            fetched = new MediaFetchResult(false, "Таймаут", null, 0);
        }


        report.PhotoFetched = fetched.Received;
        report.PhotoBytes = fetched.Size;
        report.PhotoSha256 = fetched.Content is null ? string.Empty : Sha256(fetched.Content);
        report.PhotoSha256Expected = photoOffer.Sha256;

        // 6. Вытесненный файл больше не раздаётся: пир не может его скачать.
        report.EvictedServed = await TryFetchAsync(mediaB, Channel, videoMetainfo, videoOffer.Sha256, options.EvictedWaitMs, cancellationToken).ConfigureAwait(false);

        // 7. Итог по квоте и резерву свободного места (§5.7).
        report.SeederUsed = cacheA.UsedBytes;
        report.ReaderUsed = cacheB.UsedBytes;
        report.SeederWithinLimit = cacheA.UsedBytes <= limit;
        report.ReaderWithinLimit = cacheB.UsedBytes <= limit;
        report.FreeBytes = storage.FreeBytes;
        report.ReserveBytes = new StorageQuota(0, storage.TotalBytes, storage.FreeBytes).ReserveBytes;
        report.ReserveOk = storage.FreeBytes >= report.ReserveBytes;

        report.Ok = report.VideoEvictedFirst
            && report.ActivePhotoSurvived
            && report.OverflowPhotoSaved
            && report.PhotoFetched
            && report.PhotoSha256 == report.PhotoSha256Expected
            && !report.EvictedServed
            && report.ActiveDownloadStarted
            && report.ActiveDownloadSurvived
            && report.OldFileEvicted
            && report.SeederWithinLimit
            && report.ReaderWithinLimit
            && report.ReserveOk;

        if (!report.Ok && report.Error is null)
        {
            report.Error = "Квота хранилища не сработала как ожидается.";
        }

        report.ElapsedMs = watch.ElapsedMilliseconds;
        report.FinishedAt = DateTimeOffset.UtcNow;

        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });

        if (!string.IsNullOrEmpty(options.ReportPath))
        {
            var directory = Path.GetDirectoryName(options.ReportPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await File.WriteAllTextAsync(options.ReportPath, json, cancellationToken).ConfigureAwait(false);
        }

        Console.WriteLine(json);
        return report.Ok ? 0 : 1;
    }

    /// <summary>
    /// Чистка рабочих каталогов: старый кэш и прежние настройки квоты
    /// сбили бы результат проверки.
    /// </summary>
    private static void Reset(string root)
    {
        foreach (var name in new[] { "cache-a", "cache-b", "swarm-a", "swarm-b" })
        {
            var path = Path.Combine(root, name);
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }

        foreach (var name in new[] { "a.db", "a.db-log", "b.db", "b.db-log" })
        {
            var path = Path.Combine(root, name);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    /// <summary>Квота и переключатели проверки: передачи разрешены всегда.</summary>
    private static async Task ConfigureAsync(MediaPolicyEngine policy, long limit, CancellationToken cancellationToken)
    {
        await policy.SetUnmeteredOnlyAsync(false, cancellationToken).ConfigureAwait(false);
        await policy.SetSeedOnChargingAsync(false, cancellationToken).ConfigureAwait(false);
        await policy.SetLimitAsync(limit, cancellationToken).ConfigureAwait(false);
    }


    /// <summary>
    /// Ждёт, пока загрузка встанет в активные: с этого момента запись защищена
    /// от вытеснения (MD-05). Байты принятого файла считает рой, а в кэш файл
    /// попадает после проверки, поэтому признак активности надёжнее объёма.
    /// </summary>
    private static async Task<bool> WaitForActiveAsync(
        FileMediaCache cache,
        string mediaId,
        Task<MediaFetchResult> fetch,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);

        while (DateTime.UtcNow < deadline && !fetch.IsCompleted)
        {
            var entry = cache.ListEntries().FirstOrDefault(item => item.MediaId == mediaId);
            if (entry is not null && entry.Active)
            {
                return true;
            }

            await Task.Delay(20, cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    /// <summary>
    /// Попытка скачать файл у раздающего с ограничением по времени:
    /// вернулось false — значит файл не отдаётся.
    /// </summary>
    private static async Task<bool> TryFetchAsync(
        MediaExchange reader,
        string channel,
        TorrentMetainfo metainfo,
        string sha256,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(timeoutMs);

        var fetch = reader.FetchAsync(channel, metainfo, sha256, timeout.Token);

        try
        {
            var result = await fetch.ConfigureAwait(false);
            return result.Received;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Часть лимита: размеры файлов проверки считаются от него.</summary>
    private static long Scale(long limit, double share)
    {
        var value = (long)(limit * share);
        return Math.Max(MediaLimits.DefaultPieceLength * 4L, value);
    }

    /// <summary>Данные файла: заполнитель заданного размера.</summary>
    private static byte[] Filler(long size, int seed)
    {
        var content = new byte[checked((int)size)];
        for (var index = 0; index < content.Length; index++)
        {
            content[index] = (byte)((index * seed) & 0xFF);
        }

        return content;
    }

    /// <summary>Хеш файла в том же виде, что и в событии поста.</summary>
    private static string Sha256(byte[] data)
        => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
}

/// <summary>Отчёт живой проверки квоты хранилища (AC-05).</summary>
internal sealed class QuotaCheckReport
{
    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset FinishedAt { get; set; }

    public string Machine { get; set; } = string.Empty;

    /// <summary>Лимит кэша проверки, байт (AC-05: 1 ГБ).</summary>
    public long LimitBytes { get; set; }

    /// <summary>Занято на раздающем до переполнения, байт.</summary>
    public long SeederUsedBefore { get; set; }

    /// <summary>Занято на раздающем после переполнения, байт.</summary>
    public long SeederUsedAfter { get; set; }

    /// <summary>Занято на раздающем в конце проверки, байт.</summary>
    public long SeederUsed { get; set; }

    /// <summary>Занято на читателе в конце проверки, байт.</summary>
    public long ReaderUsed { get; set; }

    /// <summary>Ролик вытеснен раньше фото (MD-05).</summary>
    public bool VideoEvictedFirst { get; set; }

    /// <summary>Активный просмотр не вытеснен (MD-05).</summary>
    public bool ActivePhotoSurvived { get; set; }

    /// <summary>Файл, вытеснивший ролик, сохранён.</summary>
    public bool OverflowPhotoSaved { get; set; }

    /// <summary>Активная загрузка началась.</summary>
    public bool ActiveDownloadStarted { get; set; }

    /// <summary>Активная загрузка не вытеснена (MD-05).</summary>
    public bool ActiveDownloadSurvived { get; set; }

    /// <summary>Неактивный старый файл вытеснен при переполнении.</summary>
    public bool OldFileEvicted { get; set; }

    /// <summary>Что вытеснилось на устройстве читателя.</summary>
    public string ReaderEvicted { get; set; } = string.Empty;

    /// <summary>Переживший файл скачан по P2P.</summary>
    public bool PhotoFetched { get; set; }

    /// <summary>Объём скачанного файла, байт.</summary>
    public long PhotoBytes { get; set; }

    /// <summary>Хеш скачанного файла.</summary>
    public string PhotoSha256 { get; set; } = string.Empty;

    /// <summary>Ожидаемый хеш файла из описания раздачи.</summary>
    public string PhotoSha256Expected { get; set; } = string.Empty;

    /// <summary>Вытесненный файл всё ещё отдаётся — так быть не должно.</summary>
    public bool EvictedServed { get; set; }

    /// <summary>Занято на раздающем не выше лимита.</summary>
    public bool SeederWithinLimit { get; set; }

    /// <summary>Занято на читателе не выше лимита.</summary>
    public bool ReaderWithinLimit { get; set; }

    /// <summary>Свободно на устройстве, байт.</summary>
    public long FreeBytes { get; set; }

    /// <summary>Резерв свободного места, байт (max(2 ГБ, 5 % ёмкости)).</summary>
    public long ReserveBytes { get; set; }

    /// <summary>Резерв соблюдён.</summary>
    public bool ReserveOk { get; set; }

    /// <summary>Проверка пройдена целиком.</summary>
    public bool Ok { get; set; }

    public string? Error { get; set; }

    public long ElapsedMs { get; set; }
}
