using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Identity;
using Roy.Core.Messages;
using Roy.Core.Protocol;
using Roy.Infrastructure.Crypto;
using Roy.Infrastructure.Security;
using Roy.Infrastructure.Storage;
using Roy.Infrastructure.Time;
using Roy.Ui.ViewModels;
using DeviceIdentity = Roy.Core.Identity.Identity;

namespace Roy.Core.Tests;

/// <summary>
/// Личные сообщения (§5.9, DM-02, DM-03, AC-09): шифрование для получателя,
/// подпись отправителя, доставка и статусы.
/// </summary>
public sealed class DirectMessageTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "dm-" + Guid.NewGuid().ToString("N"));

    private readonly List<LiteDbLocalStore> _stores = [];

    public void Dispose()
    {
        foreach (var store in _stores)
        {
            store.Dispose();
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void Конверт_шифруется_и_расшифровывается_получателем()
    {
        var crypto = new SodiumDirectMessageCrypto();
        var keys = new SodiumKeyGenerator().Generate();
        var plaintext = System.Text.Encoding.UTF8.GetBytes("Привет, Марина");
        var aad = System.Text.Encoding.UTF8.GetBytes("aad");

        var sealedBox = crypto.Seal(plaintext, keys.X25519PublicKey, aad);
        var opened = crypto.Open(sealedBox.Ciphertext, sealedBox.EphemeralPublicKey, sealedBox.Nonce, keys.X25519SecretKey, aad);

        Assert.Equal(plaintext, opened);
        Assert.NotEqual(plaintext, sealedBox.Ciphertext);
        Assert.Equal(24, sealedBox.Nonce.Length);
        Assert.Equal(32, sealedBox.EphemeralPublicKey.Length);
    }

    [Fact]
    public void Конверт_не_расшифровывается_чужим_ключом()
    {
        var crypto = new SodiumDirectMessageCrypto();
        var keys = new SodiumKeyGenerator().Generate();
        var other = new SodiumKeyGenerator().Generate();
        var aad = System.Text.Encoding.UTF8.GetBytes("aad");

        var sealedBox = crypto.Seal(
            System.Text.Encoding.UTF8.GetBytes("секрет"),
            keys.X25519PublicKey,
            aad);

        Assert.ThrowsAny<Exception>(() => crypto.Open(
            sealedBox.Ciphertext,
            sealedBox.EphemeralPublicKey,
            sealedBox.Nonce,
            other.X25519SecretKey,
            aad));
    }

    [Fact]
    public void Топик_диалога_одинаков_у_обеих_сторон()
    {
        var first = DirectMessageTopic.For("ed25519:aaa", "ed25519:bbb");
        var second = DirectMessageTopic.For("ed25519:bbb", "ed25519:aaa");

        Assert.Equal(first, second);
        Assert.StartsWith(DirectMessageTopic.Prefix, first, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Сообщение_доходит_и_дешифруется_получателем()
    {
        var ct = TestContext.Current.CancellationToken;
        var (a, b) = await CreatePairAsync(ct);

        var sent = await a.Messaging.SendAsync(
            b.Identity.Fingerprint,
            KeyFingerprint.Create(b.Identity.Keys.X25519PublicKey),
            b.Identity.ChannelId,
            "Привет! Это личное сообщение.",
            ct);

        Assert.Equal(DirectMessageStatus.Sent, sent.Status);

        var envelope = Assert.Single(a.Transport.Published, m => m.Kind == SyncMessageKinds.Direct);
        var received = await b.Messaging.ReceiveAsync(envelope, ct);

        Assert.NotNull(received);
        Assert.Equal("Привет! Это личное сообщение.", received!.Text);
        Assert.False(received.Outgoing);
        Assert.Equal(DirectMessageStatus.Delivered, received.Status);

        // Получатель подтвердил доставку — отправитель переводит сообщение в «доставлено».
        var ack = Assert.Single(b.Transport.Published, m => m.Kind == SyncMessageKinds.DirectAck);
        Assert.True(await a.Messaging.ApplyAckAsync(ack, ct));

        var history = await a.Messaging.HistoryAsync(b.Identity.Fingerprint, ct);
        Assert.Single(history);
        Assert.Equal(DirectMessageStatus.Delivered, history[0].Status);
    }

    [Fact]
    public async Task Подделанный_конверт_отклоняется()
    {
        var ct = TestContext.Current.CancellationToken;
        var (a, b) = await CreatePairAsync(ct);

        await a.Messaging.SendAsync(
            b.Identity.Fingerprint,
            KeyFingerprint.Create(b.Identity.Keys.X25519PublicKey),
            b.Identity.ChannelId,
            "Привет",
            ct);

        var envelope = Assert.Single(a.Transport.Published, m => m.Kind == SyncMessageKinds.Direct);

        // Подмена шифротекста: подпись больше не сходится.
        var payload = (JsonObject)envelope.Payload.DeepClone();
        var ciphertext = Convert.FromBase64String(payload["ciphertext"]!.GetValue<string>());
        ciphertext[0] ^= 0xFF;
        payload["ciphertext"] = Convert.ToBase64String(ciphertext);

        var received = await b.Messaging.ReceiveAsync(new SyncMessage(envelope.Kind, envelope.Channel, payload), ct);

        Assert.Null(received);
        Assert.Empty(await b.Messaging.HistoryAsync(a.Identity.Fingerprint, ct));
    }

    [Fact]
    public async Task Без_сети_сообщение_остаётся_в_очереди()
    {
        var ct = TestContext.Current.CancellationToken;
        var (a, b) = await CreatePairAsync(ct);
        a.Transport.IsAvailable = false;

        var sent = await a.Messaging.SendAsync(
            b.Identity.Fingerprint,
            KeyFingerprint.Create(b.Identity.Keys.X25519PublicKey),
            b.Identity.ChannelId,
            "Оставлю на потом",
            ct);

        Assert.Equal(DirectMessageStatus.Waiting, sent.Status);
        Assert.Empty(a.Transport.Published);

        // Очередь уходит позже, когда сеть появилась (DM-04).
        a.Transport.IsAvailable = true;
        Assert.Equal(1, await a.Messaging.FlushAsync(ct));
        Assert.Single(a.Transport.Published, m => m.Kind == SyncMessageKinds.Direct);
    }

    [Fact]
    public async Task Конверт_доходит_через_подписку_и_подтверждается()
    {
        var ct = TestContext.Current.CancellationToken;
        var (a, b) = await CreateConnectedPairAsync(ct);

        var ui = new UiQueue();
        var hubA = new DirectMessageHub(a.Messaging, a.Transport, ui.Post);
        var hubB = new DirectMessageHub(b.Messaging, b.Transport, ui.Post);
        var received = new List<DirectMessageRecord>();
        hubB.MessageReceived += (_, record) => received.Add(record);

        // Получатель подписан на топик диалога — так же, как это делает экран переписки.
        b.Transport.SubscribeTopic(DirectMessageTopic.For(a.Identity.Fingerprint, b.Identity.Fingerprint));

        await a.Messaging.SendAsync(
            b.Identity.Fingerprint,
            KeyFingerprint.Create(b.Identity.Keys.X25519PublicKey),
            b.Identity.ChannelId,
            "Привет из петли",
            ct);

        await WaitForAsync(() => Task.FromResult(received.Count == 1), ui, ct);

        Assert.Equal("Привет из петли", received[0].Text);
        Assert.False(received[0].Outgoing);

        // Подтверждение доставки возвращает отправителю статус «доставлено» (DM-03).
        await WaitForAsync(
            async () =>
            {
                var history = await a.Messaging.HistoryAsync(b.Identity.Fingerprint, ct);
                return history.Count == 1 && history[0].Status == DirectMessageStatus.Delivered;
            },
            ui,
            ct);
    }

    [Fact]
    public async Task Экран_переписки_показывает_сообщение_и_статус_доставки()
    {
        var ct = TestContext.Current.CancellationToken;
        var (a, b) = await CreateConnectedPairAsync(ct);

        var ui = new UiQueue();
        var hubA = new DirectMessageHub(a.Messaging, a.Transport, ui.Post);
        var hubB = new DirectMessageHub(b.Messaging, b.Transport, ui.Post);

        var chatA = new ChatViewModel(a.Messaging, a.Transport, hubA, a.Vault);
        var chatB = new ChatViewModel(b.Messaging, b.Transport, hubB, b.Vault);

        await chatA.OpenAsync(
            b.Identity.Fingerprint,
            KeyFingerprint.Create(b.Identity.Keys.X25519PublicKey),
            b.Identity.ChannelId,
            "Марина",
            "Канал");
        await chatB.OpenAsync(
            a.Identity.Fingerprint,
            KeyFingerprint.Create(a.Identity.Keys.X25519PublicKey),
            a.Identity.ChannelId,
            "Иван",
            "Канал");

        chatA.Input = "Привет из экрана переписки";
        await chatA.SendCommand.ExecuteAsync(null);

        // Получатель видит расшифрованное сообщение в своей переписке.
        await WaitForAsync(() => Task.FromResult(chatB.Messages.Count == 1), ui, ct);

        Assert.Equal("Привет из экрана переписки", chatB.Messages[0].Text);
        Assert.Equal("доставлено", chatB.Messages[0].StatusLabel);

        // Отправитель видит подтверждение доставки в своей переписке.
        await WaitForAsync(
            async () =>
            {
                await chatA.RefreshCommand.ExecuteAsync(null);
                return chatA.Messages.Count == 1 && chatA.Messages[0].StatusLabel == "доставлено";
            },
            ui,
            ct);
    }

    private async Task<(Peer A, Peer B)> CreatePairAsync(CancellationToken cancellationToken)
    {
        var storeA = new LiteDbLocalStore(Path.Combine(_root, "a.db"));
        var storeB = new LiteDbLocalStore(Path.Combine(_root, "b.db"));
        _stores.Add(storeA);
        _stores.Add(storeB);

        var vaultA = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), storeA);
        var vaultB = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), storeB);
        var signer = new SodiumEd25519Signer();
        var clock = new SystemClock();
        var crypto = new SodiumDirectMessageCrypto();

        var identityA = await vaultA.GetOrCreateAsync(cancellationToken).ConfigureAwait(false);
        var identityB = await vaultB.GetOrCreateAsync(cancellationToken).ConfigureAwait(false);

        // Взаимная подписка: каждый видит манифест другого и знает его как автора.
        await storeA.SaveManifestAsync(
            ManifestOf(identityB),
            Array.Empty<byte>(),
            cancellationToken).ConfigureAwait(false);
        await storeA.SubscribeAsync(identityB.ChannelId, cancellationToken).ConfigureAwait(false);

        await storeB.SaveManifestAsync(
            ManifestOf(identityA),
            Array.Empty<byte>(),
            cancellationToken).ConfigureAwait(false);
        await storeB.SubscribeAsync(identityA.ChannelId, cancellationToken).ConfigureAwait(false);

        var transportA = new FakeTransport();
        var transportB = new FakeTransport();

        var messagingA = new DirectMessaging(storeA, vaultA, signer, crypto, transportA, clock);
        var messagingB = new DirectMessaging(storeB, vaultB, signer, crypto, transportB, clock);

        return (
            new Peer(identityA, transportA, messagingA, vaultA),
            new Peer(identityB, transportB, messagingB, vaultB));
    }

    /// <summary>Пара, у которой транспорты соединены петлёй: сообщения идут соседу.</summary>
    private async Task<(Peer A, Peer B)> CreateConnectedPairAsync(CancellationToken cancellationToken)
    {
        var storeA = new LiteDbLocalStore(Path.Combine(_root, "loop-a.db"));
        var storeB = new LiteDbLocalStore(Path.Combine(_root, "loop-b.db"));
        _stores.Add(storeA);
        _stores.Add(storeB);

        var vaultA = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), storeA);
        var vaultB = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), storeB);
        var signer = new SodiumEd25519Signer();
        var clock = new SystemClock();
        var crypto = new SodiumDirectMessageCrypto();

        var identityA = await vaultA.GetOrCreateAsync(cancellationToken).ConfigureAwait(false);
        var identityB = await vaultB.GetOrCreateAsync(cancellationToken).ConfigureAwait(false);

        await storeA.SaveManifestAsync(
            ManifestOf(identityB),
            Array.Empty<byte>(),
            cancellationToken).ConfigureAwait(false);
        await storeA.SubscribeAsync(identityB.ChannelId, cancellationToken).ConfigureAwait(false);

        await storeB.SaveManifestAsync(
            ManifestOf(identityA),
            Array.Empty<byte>(),
            cancellationToken).ConfigureAwait(false);
        await storeB.SubscribeAsync(identityA.ChannelId, cancellationToken).ConfigureAwait(false);

        var transportA = new LoopbackTransport();
        var transportB = new LoopbackTransport();
        transportA.Peer = transportB;
        transportB.Peer = transportA;

        var messagingA = new DirectMessaging(storeA, vaultA, signer, crypto, transportA, clock);
        var messagingB = new DirectMessaging(storeB, vaultB, signer, crypto, transportB, clock);

        return (
            new Peer(identityA, transportA, messagingA, vaultA),
            new Peer(identityB, transportB, messagingB, vaultB));
    }

    /// <summary>
    /// Ждёт наступления состояния: сеть и обработчики работают в фоне.
    /// Очередь интерфейса выполняется на каждом шаге — как это делает поток UI.
    /// </summary>
    private static async Task WaitForAsync(Func<Task<bool>> condition, UiQueue ui, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);

        while (DateTime.UtcNow < deadline)
        {
            ui.Drain();

            if (await condition())
            {
                return;
            }

            await Task.Delay(50, cancellationToken);
        }

        Assert.Fail("Ожидаемое состояние не наступило за отведённое время.");
    }

    /// <summary>Очередь действий интерфейса: тест выполняет их сам, как поток UI.</summary>
    private sealed class UiQueue
    {
        private readonly ConcurrentQueue<Action> _queue = new();

        public void Post(Action action) => _queue.Enqueue(action);

        /// <summary>Выполняет накопленные действия — так же, как поток интерфейса.</summary>
        public void Drain()
        {
            while (_queue.TryDequeue(out var action))
            {
                action();
            }
        }
    }

    private static ChannelManifest ManifestOf(DeviceIdentity identity) => new(
        identity.ChannelId,
        ProtocolVersion.Current,
        Epoch: 1,
        Owner: new ManifestOwner(
            KeyFingerprint.Create(identity.Keys.Ed25519PublicKey),
            KeyFingerprint.Create(identity.Keys.X25519PublicKey)),
        Name: "Канал",
        Description: "Канал для личных сообщений.",
        IdenticonSeed: identity.Fingerprint,
        Authors:
        [
            new ManifestAuthor(
                KeyFingerprint.Create(identity.Keys.Ed25519PublicKey),
                KeyFingerprint.Create(identity.Keys.X25519PublicKey),
                ManifestRoles.Owner),
        ],
        Posting: ChannelManifest.DefaultPostingPolicy,
        CreatedAt: DateTimeOffset.UtcNow);

    private sealed record Peer(
        DeviceIdentity Identity,
        FakeTransport Transport,
        DirectMessaging Messaging,
        IIdentityVault Vault);

    /// <summary>
    /// Транспорт с подписками по топикам и видам сообщений: так же, как в сети,
    /// конверт приходит только в свой диалог.
    /// </summary>
    internal class FakeTransport : INetworkSyncTransport
    {
        private readonly HashSet<string> _topics = new(StringComparer.Ordinal);

        /// <summary>Сегменты журнала: в тестах DHT не используется.</summary>
        public Task PublishSegmentAsync(SegmentPointer pointer, byte[] content, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        /// <summary>Головы канала: в тестах DHT не используется.</summary>
        public Task PublishChannelHeadsAsync(ChannelHeads heads, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        /// <summary>Указатели сегментов: в тестах DHT не используется.</summary>
        public Task<IReadOnlyList<SegmentPointer>> FindSegmentPointersAsync(string channelId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SegmentPointer>>([]);

        /// <summary>Содержимое сегмента: в тестах DHT не используется.</summary>
        public Task<byte[]?> DownloadSegmentAsync(string hash, CancellationToken cancellationToken = default)
            => Task.FromResult<byte[]?>(null);

        /// <summary>Манифест в DHT: в тестах DHT не используется.</summary>
        public Task PublishManifestAsync(string channelId, byte[] content, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        /// <summary>Провайдеры манифеста: в тестах DHT не используется.</summary>
        public Task<IReadOnlyList<string>> FindManifestProvidersAsync(string channelId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>([]);

        /// <summary>Манифест из DHT: в тестах DHT не используется.</summary>
        public Task<byte[]?> DownloadManifestAsync(string channelId, CancellationToken cancellationToken = default)
            => Task.FromResult<byte[]?>(null);

        private readonly Dictionary<string, List<Action<SyncMessage>>> _handlers = new(StringComparer.Ordinal);

        public List<SyncMessage> Published { get; } = [];

        public bool IsAvailable { get; set; } = true;

        public string Description => "Тестовый транспорт";

        public string PeerId => "fake-peer";

        public string ListenAddress => "fake";

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void AddPeer(string multiaddress)
        {
        }

        public void SubscribeChannel(string channelId)
        {
        }

        public void UnsubscribeChannel(string channelId)
        {
        }

        public virtual void SubscribeTopic(string topicId) => _topics.Add(topicId);

        public virtual void UnsubscribeTopic(string topicId) => _topics.Remove(topicId);

        /// <summary>Подписан ли транспорт на топик диалога.</summary>
        public bool IsSubscribed(string topicId) => _topics.Contains(topicId);

        public virtual Task PublishMessageAsync(SyncMessage message, CancellationToken cancellationToken = default)
        {
            Published.Add(message);
            return Task.CompletedTask;
        }

        /// <summary>Передаёт сообщение подписчикам по виду — как это делает сеть.</summary>
        public void Deliver(SyncMessage message)
        {
            if (!_handlers.TryGetValue(message.Kind, out var list))
            {
                return;
            }

            foreach (var handler in list)
            {
                handler(message);
            }
        }

        public Task<IReadOnlyList<SyncMessage>> ReceiveMessagesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SyncMessage>>([]);

        public IDisposable SubscribeMessages(string kind, Action<SyncMessage> handler)
        {
            if (!_handlers.TryGetValue(kind, out var list))
            {
                list = [];
                _handlers[kind] = list;
            }

            list.Add(handler);
            return new Subscription(() => list.Remove(handler));
        }

        public Task PublishAsync(SignedEvent evt, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<SignedEvent>> ReceiveAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SignedEvent>>([]);

        private sealed class Subscription : IDisposable
        {
            private readonly Action _dispose;

            public Subscription(Action dispose) => _dispose = dispose;

            public void Dispose() => _dispose();
        }
    }

    /// <summary>Петля из двух транспортов: опубликованное сообщение идёт соседу.</summary>
    private sealed class LoopbackTransport : FakeTransport
    {
        public FakeTransport? Peer { get; set; }

        public override Task PublishMessageAsync(SyncMessage message, CancellationToken cancellationToken = default)
        {
            base.PublishMessageAsync(message, cancellationToken);

            var peer = Peer;
            if (peer is not null && peer.IsSubscribed(message.Channel))
            {
                peer.Deliver(message);
            }

            return Task.CompletedTask;
        }
    }
}
