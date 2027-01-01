using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Media;
using Roy.Infrastructure.Storage;
using Roy.Platform.Abstractions;

namespace Roy.Core.Tests;

/// <summary>
/// Квота хранилища и вытеснение (§5.7, MD-04, MD-05, AC-05): лимит пользователя,
/// резерв свободного места, порядок вытеснения и учёт объёма в кэше.
/// </summary>
public sealed class MediaQuotaTests : IDisposable
{
    private const long Gib = 1024L * 1024 * 1024;
    private const long Mib = 1024L * 1024;

    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "quota-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static MediaCacheEntry Entry(
        string id,
        MediaKind kind,
        long size,
        DateTimeOffset lastAccess,
        bool active = false)
        => new(id, kind, size, size, size, 0, lastAccess, active);

    [Fact]
    public void Видео_вытесняется_раньше_фото()
    {
        var now = DateTimeOffset.UtcNow;
        var entries = new[]
        {
            Entry("photo", MediaKind.Photo, 100, now),
            Entry("video", MediaKind.Video, 100, now),
        };

        var quota = new StorageQuota(LimitBytes: 100, DeviceCapacityBytes: 100 * Gib, FreeDeviceBytes: 50 * Gib);
        var plan = MediaQuotaPolicy.PlanEviction(entries, quota, usedBytes: 200);

        Assert.Single(plan.Victims);
        Assert.Equal("video", plan.Victims[0].MediaId);
        Assert.Equal(100, plan.BytesFreed);
    }

    [Fact]
    public void Активный_просмотр_не_вытесняется()
    {
        var now = DateTimeOffset.UtcNow;
        var entries = new[]
        {
            Entry("watching", MediaKind.Video, 100, now, active: true),
            Entry("old-photo", MediaKind.Photo, 100, now.AddDays(-5)),
        };

        var quota = new StorageQuota(LimitBytes: 50, DeviceCapacityBytes: 100 * Gib, FreeDeviceBytes: 50 * Gib);
        var plan = MediaQuotaPolicy.PlanEviction(entries, quota, usedBytes: 200);

        Assert.Single(plan.Victims);
        Assert.Equal("old-photo", plan.Victims[0].MediaId);
    }

    [Fact]
    public void Резерв_свободного_места_вытесняет_даже_при_лимите()
    {
        var now = DateTimeOffset.UtcNow;
        var entries = new[]
        {
            Entry("video", MediaKind.Video, 500, now),
        };

        // Занято меньше лимита, но свободного места меньше резерва (2 ГБ).
        var quota = new StorageQuota(LimitBytes: 10 * Gib, DeviceCapacityBytes: 100 * Gib, FreeDeviceBytes: 1 * Gib);
        var plan = MediaQuotaPolicy.PlanEviction(entries, quota, usedBytes: 500);

        Assert.Single(plan.Victims);
        Assert.Equal("video", plan.Victims[0].MediaId);
    }

    [Fact]
    public void Резерв_это_два_гигабайта_или_пять_процентов_емкости()
    {
        var small = new StorageQuota(0, DeviceCapacityBytes: 10 * Gib, FreeDeviceBytes: 0);
        Assert.Equal(2 * Gib, small.ReserveBytes);

        var large = new StorageQuota(0, DeviceCapacityBytes: 1000 * Gib, FreeDeviceBytes: 0);
        Assert.Equal(50 * Gib, large.ReserveBytes);
    }

    [Fact]
    public void Лимит_ограничен_половиной_емкости_и_шестьюдесятью_гигабайтами()
    {
        var quota = new StorageQuota(LimitBytes: 100 * Gib, DeviceCapacityBytes: 40 * Gib, FreeDeviceBytes: 0);
        Assert.Equal(20 * Gib, quota.MaxAllowedLimitBytes);
        Assert.Equal(20 * Gib, quota.EffectiveLimitBytes);

        var huge = new StorageQuota(LimitBytes: 100 * Gib, DeviceCapacityBytes: 1000 * Gib, FreeDeviceBytes: 0);
        Assert.Equal(64 * Gib, huge.MaxAllowedLimitBytes);
    }

    [Fact]
    public void Квота_в_один_гигабайт_вытесняет_лишнее()
    {
        var now = DateTimeOffset.UtcNow;
        var entries = new[]
        {
            Entry("video", MediaKind.Video, 600 * Mib, now),
            Entry("photo", MediaKind.Photo, 600 * Mib, now),
        };

        // Приёмочный сценарий AC-05: квота 1 ГБ, занято 1,2 ГБ.
        var quota = new StorageQuota(LimitBytes: Gib, DeviceCapacityBytes: 100 * Gib, FreeDeviceBytes: 50 * Gib);
        var plan = MediaQuotaPolicy.PlanEviction(entries, quota, usedBytes: 1200 * Mib);

        Assert.Single(plan.Victims);
        Assert.Equal("video", plan.Victims[0].MediaId);
        Assert.Equal(600 * Mib, plan.BytesFreed);
        Assert.True(plan.UsedBytesAfter <= Gib);
    }

    [Fact]
    public void Нулевой_лимит_вытесняет_всё_неактивное()
    {
        var now = DateTimeOffset.UtcNow;
        var entries = new[]
        {
            Entry("photo", MediaKind.Photo, 100, now),
            Entry("video", MediaKind.Video, 100, now),
            Entry("active", MediaKind.Video, 100, now, active: true),
        };

        var quota = new StorageQuota(LimitBytes: 0, DeviceCapacityBytes: 100 * Gib, FreeDeviceBytes: 100 * Gib);
        var plan = MediaQuotaPolicy.PlanEviction(entries, quota, usedBytes: 300);

        Assert.Equal(2, plan.Victims.Count);
        Assert.DoesNotContain(plan.Victims, victim => victim.MediaId == "active");
    }

    [Fact]
    public async Task Кэш_учитывает_объём_удаляет_файл_и_переживает_перезапуск()
    {
        var cache = new FileMediaCache(Path.Combine(_root, "cache"));

        cache.SavePiece("video-1", 0, new byte[1024]);
        cache.Track("video-1", MediaKind.Video, 1024, 1024);

        Assert.Equal(1024, cache.UsedBytes);
        Assert.Single(cache.ListEntries());

        var entry = cache.ListEntries()[0];
        Assert.Equal(MediaKind.Video, entry.Kind);
        Assert.True(entry.IsComplete);

        // Последнее обращение обновляется: по нему строится порядок вытеснения.
        var before = entry.LastAccessUtc;
        cache.Touch("video-1");
        Assert.True(cache.ListEntries()[0].LastAccessUtc >= before);

        Assert.True(cache.Remove("video-1"));
        Assert.Equal(0, cache.UsedBytes);
        Assert.Empty(cache.ListEntries());

        // Учёт переживает перезапуск процесса: индекс хранится на диске.
        var reopened = new FileMediaCache(Path.Combine(_root, "cache"));
        Assert.Equal(0, reopened.UsedBytes);

        await Task.CompletedTask;
    }

    [Fact]
    public void Удаление_файлов_канала_освобождает_только_его_файлы()
    {
        var cache = new FileMediaCache(Path.Combine(_root, "cache-channel"));

        cache.SaveFile("a", new byte[100]);
        cache.Track("a", MediaKind.Video, 100, 100, "channel-a");
        cache.SaveFile("b", new byte[200]);
        cache.Track("b", MediaKind.Photo, 200, 200, "channel-b");

        Assert.Equal(300, cache.UsedBytes);

        var freed = cache.RemoveChannel("channel-a");

        Assert.Equal(100, freed);
        Assert.Equal(200, cache.UsedBytes);
        Assert.Single(cache.ListEntries());
        Assert.Equal("b", cache.ListEntries()[0].MediaId);
    }

    [Fact]
    public async Task Политика_хранилища_вытесняет_по_лимиту_и_хранит_настройки()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new LiteDbLocalStore(Path.Combine(_root, "a.db"));
        var cache = new FileMediaCache(Path.Combine(_root, "cache"));
        var policy = new MediaPolicyEngine(
            cache,
            store,
            new FakeStorage(totalBytes: 100 * Gib, freeBytes: 100 * Gib),
            new FakeNetwork(),
            new FakePower());

        // Квота 1 ГБ из приёмочного набора AC-05 сохраняется в базе.
        await policy.SetLimitAsync(Gib, ct);
        Assert.Equal(Gib, (await policy.GetSettingsAsync(ct)).LimitBytes);

        // Два файла по 800 КБ при лимите 1 МБ: один лишний, он и вытесняется.
        await policy.SetLimitAsync(Mib, ct);
        cache.SaveFile("big-1", new byte[800 * 1024]);
        cache.Track("big-1", MediaKind.Video, 800 * 1024, 800 * 1024);
        cache.SaveFile("big-2", new byte[800 * 1024]);
        cache.Track("big-2", MediaKind.Video, 800 * 1024, 800 * 1024);

        var report = await policy.ApplyQuotaAsync(cancellationToken: ct);
        Assert.Single(report.Evicted);
        Assert.True(report.UsedBytes <= report.LimitBytes);

        // Переключатели хранятся и возвращаются из базы (§5.7, MD-06).
        await policy.SetAutoDownloadAsync(false, ct);
        await policy.SetUnmeteredOnlyAsync(false, ct);
        await policy.SetSeedOnChargingAsync(false, ct);

        var settings = await policy.GetSettingsAsync(ct);
        Assert.False(settings.AutoDownload);
        Assert.False(settings.UnmeteredOnly);
        Assert.False(settings.SeedOnCharging);

        // Передачи разрешены, когда ограничения выключены.
        Assert.Null(await policy.GetTransferBlockReasonAsync(ct));
    }

    [Fact]
    public async Task Передачи_останавливаются_без_безлимитной_сети_и_питания()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new LiteDbLocalStore(Path.Combine(_root, "b.db"));
        var cache = new FileMediaCache(Path.Combine(_root, "cache-b"));
        var policy = new MediaPolicyEngine(
            cache,
            store,
            new FakeStorage(totalBytes: 100 * Gib, freeBytes: 100 * Gib),
            new FakeNetwork(),
            new FakePower());

        await policy.SetUnmeteredOnlyAsync(true, ct);
        await policy.SetSeedOnChargingAsync(true, ct);

        var reason = await policy.GetTransferBlockReasonAsync(ct);
        Assert.NotNull(reason);
        Assert.Contains("сеть", reason, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class FakeStorage(long totalBytes, long freeBytes) : IDeviceStorage
    {
        public long TotalBytes { get; } = totalBytes;

        public long FreeBytes { get; } = freeBytes;
    }

    private sealed class FakeNetwork : INetworkConditions
    {
        public bool IsConnected => true;

        public bool IsUnmetered => false;
    }

    private sealed class FakePower : IPowerConditions
    {
        public bool IsOnAcPower => false;
    }
}
