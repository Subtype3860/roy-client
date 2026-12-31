using System.Security.Cryptography;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Protocol;
using Roy.Infrastructure.Crypto;
using Roy.Infrastructure.Security;
using Roy.Infrastructure.Storage;
using Roy.Infrastructure.Time;
using Roy.Platform.Abstractions;

namespace Roy.Core.Tests;

/// <summary>
/// Сквозной тест вертикального среза этапа 1: личность → личный канал → подписанный манифест →
/// публикация поста → чтение ленты. Проверяет весь путь данных на реальных реализациях.
/// </summary>
public sealed class VerticalSliceTests : IDisposable
{
    // Временные данные тестов живут рядом с сборкой: каталог данных ОС может быть недоступен
    // для записи в CI-песочнице, а путь внутри проекта гарантированно доступен.
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "roy-" + Guid.NewGuid().ToString("N"));

    private LiteDbLocalStore? _store;

    public void Dispose()
    {
        // Хранилище держит файлы открытыми — освобождаем перед удалением каталога.
        _store?.Dispose();

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Первый_запуск_создаёт_личность_канал_и_подписку()
    {
        var harness = CreateHarness();

        var result = await harness.Bootstrap.RunAsync(TestContext.Current.CancellationToken);

        Assert.True(result.Created);
        Assert.StartsWith("chan:", result.Identity.ChannelId, StringComparison.Ordinal);
        Assert.StartsWith("ed25519:", result.Identity.Fingerprint, StringComparison.Ordinal);
        Assert.Equal("Мой канал", result.Manifest.Name);

        var subscriptions = await harness.Store.LoadSubscribedChannelsAsync(TestContext.Current.CancellationToken);
        Assert.Equal([result.Identity.ChannelId], subscriptions);

        var stored = await harness.Store.LoadManifestAsync(
            result.Identity.ChannelId,
            TestContext.Current.CancellationToken);
        Assert.NotNull(stored);
        Assert.Equal(result.Manifest.Channel, stored!.Channel);
    }

    [Fact]
    public async Task Повторный_запуск_не_пересоздаёт_личность()
    {
        var harness = CreateHarness();

        var first = await harness.Bootstrap.RunAsync(TestContext.Current.CancellationToken);
        var second = await harness.Bootstrap.RunAsync(TestContext.Current.CancellationToken);

        Assert.True(first.Created);
        Assert.False(second.Created);
        Assert.Equal(first.Identity.ChannelId, second.Identity.ChannelId);
        Assert.Equal(first.Identity.Fingerprint, second.Identity.Fingerprint);
    }

    [Fact]
    public async Task Опубликованный_пост_появляется_в_ленте()
    {
        var harness = CreateHarness();
        await harness.Bootstrap.RunAsync(TestContext.Current.CancellationToken);

        var signed = await harness.Publish.RunAsync(
            "Первая новость в своём канале.",
            TestContext.Current.CancellationToken);

        Assert.StartsWith("sha256:", signed.Id, StringComparison.Ordinal);
        Assert.Equal(EventTypes.PostCreate, signed.Payload["type"]?.GetValue<string>());
        Assert.Equal(
            "Первая новость в своём канале.",
            signed.Payload["text"]?.GetValue<string>());

        var feed = await harness.Feed.RunAsync(null, TestContext.Current.CancellationToken);

        var item = Assert.Single(feed);
        Assert.Equal(signed.Id, item.EventId);
        Assert.Equal("Первая новость в своём канале.", item.Text);
        Assert.Equal("Мой канал", item.ChannelName);
        Assert.False(item.SuspiciousTime);
    }

    [Fact]
    public async Task Подпись_поста_проверяется_открытым_ключом()
    {
        var harness = CreateHarness();
        await harness.Bootstrap.RunAsync(TestContext.Current.CancellationToken);

        var signed = await harness.Publish.RunAsync(
            "Подписанное сообщение.",
            TestContext.Current.CancellationToken);

        var identity = await harness.Vault.LoadAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(identity);

        var verified = EventSigning.Verify(signed, harness.Signer, identity!.Keys.Ed25519PublicKey);

        Assert.True(verified);
    }

    [Fact]
    public async Task Счётчик_Lamport_увеличивается_между_публикациями()
    {
        var harness = CreateHarness();
        await harness.Bootstrap.RunAsync(TestContext.Current.CancellationToken);

        var first = await harness.Publish.RunAsync("Первая.", TestContext.Current.CancellationToken);
        var second = await harness.Publish.RunAsync("Вторая.", TestContext.Current.CancellationToken);

        Assert.Equal(1L, first.Payload["lamport"]?.GetValue<long>());
        Assert.Equal(2L, second.Payload["lamport"]?.GetValue<long>());
    }

    private Harness CreateHarness()
    {
        var store = new LiteDbLocalStore(Path.Combine(_root, "roy.db"));
        _store = store;
        var signer = new SodiumEd25519Signer();
        var keys = new SodiumKeyGenerator();
        var vault = new SodiumIdentityVault(keys, new TestSecretStore(), store);
        var clock = new SystemClock();

        return new Harness(
            store,
            vault,
            signer,
            new BootstrapIdentity(vault, store, signer, clock),
            new PublishTextPost(store, vault, signer, clock),
            new ReadFeed(store));
    }

    private sealed record Harness(
        LiteDbLocalStore Store,
        SodiumIdentityVault Vault,
        SodiumEd25519Signer Signer,
        BootstrapIdentity Bootstrap,
        PublishTextPost Publish,
        ReadFeed Feed);
}
