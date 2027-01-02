using System.Diagnostics;
using System.Text.Json;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Identity;
using Roy.Core.Media;
using Roy.Core.Messages;
using Roy.Core.Protocol;
using Roy.Infrastructure.Crypto;
using Roy.Infrastructure.Media;
using Roy.Infrastructure.Security;
using Roy.Infrastructure.Storage;
using Roy.Infrastructure.Sync;
using Roy.Infrastructure.Time;
using Roy.Platform.Desktop;

namespace Roy.Desktop;

/// <summary>
/// Сквозной прогон обмена между двумя экземплярами приложения «Рой» (AC-02, AC-03,
/// AC-07, AC-09, AC-11): лента, комментарии, личные сообщения и раздача медиа.
/// Запускается без окна: тот же бинарник приложения, только с параметрами сценария.
/// Одна сторона — владелец канала, вторая — читатель.
/// </summary>
internal static class ExchangeHost
{
    /// <summary>Текст новости автора канала.</summary>
    private const string AuthorPostText = "Новость автора канала";

    /// <summary>Текст новости автора с фото.</summary>
    private const string AuthorMediaText = "Фото автора канала";

    /// <summary>Текст комментария автора.</summary>
    private const string AuthorCommentText = "Комментарий автора канала";

    /// <summary>Текст комментария читателя.</summary>
    private const string ReaderCommentText = "Комментарий читателя канала";

    /// <summary>Текст личного сообщения автора.</summary>
    private const string AuthorDirectText = "Личное сообщение от автора канала";

    /// <summary>Текст личного сообщения читателя.</summary>
    private const string ReaderDirectText = "Личное сообщение от читателя канала";

    public static async Task<int> RunAsync(ExchangeOptions options, CancellationToken cancellationToken = default)
    {
        var watch = Stopwatch.StartNew();
        Directory.CreateDirectory(options.ExchangeDirectory);

        var paths = new DesktopAppPaths();
        var secrets = DesktopSecretStore.Create(paths.DataDirectory);
        using var store = new LiteDbLocalStore(paths.DatabasePath);
        var signer = new SodiumEd25519Signer();
        var keys = new SodiumKeyGenerator();
        var vault = new SodiumIdentityVault(keys, secrets, store);
        var clock = new SystemClock();

        await using var transport = new LibP2pSyncTransport(listenHost: "0.0.0.0", advertisedHost: options.AdvertisedHost);
        await transport.StartAsync(cancellationToken).ConfigureAwait(false);

        // Личность и личный канал устройства (ID-01).
        var identity = await new BootstrapIdentity(vault, store, signer, clock)
            .RunAsync(cancellationToken).ConfigureAwait(false);

        var cache = new FileMediaCache(paths.CacheDirectory, clock);

        // Рой раздачи BitTorrent v2: медиа идёт между пирами, а libp2p-топик несёт
        // только объявление раздачи с адресом пира (§4.2).
        using var swarm = new MonoTorrentSwarm(
            Path.Combine(options.ExchangeDirectory, "swarm"),
            options.AdvertisedHost);

        var media = new MediaExchange(cache, transport, swarm);
        var sync = new SyncChannelEvents(
            store,
            transport,
            signer,
            clock,
            transport,
            new JournalSegments(store, signer),
            new PublishManifest(store, vault, signer, clock, transport),
            media);
        var direct = new DirectMessaging(store, vault, signer, new SodiumDirectMessageCrypto(), transport, clock);

        var context = new ExchangeContext
        {
            Options = options,
            Store = store,
            Signer = signer,
            Vault = vault,
            Clock = clock,
            Transport = transport,
            Identity = identity.Identity,
            Cache = cache,
            Media = media,
            Sync = sync,
            Direct = direct,
        };

        // Подписка на личные сообщения — до всякого обмена: конверт, пришедший до подписки,
        // попадает в общую очередь и там теряется (DM-02).
        using var directSubscription = transport.SubscribeMessages(SyncMessageKinds.Direct, message =>
        {
            Interlocked.Increment(ref context.DirectSeen);
            _ = Task.Run(async () =>
            {
                var record = await direct.ReceiveAsync(message, CancellationToken.None).ConfigureAwait(false);
                if (record is null)
                {
                    Interlocked.Increment(ref context.DirectRejected);
                    return;
                }

                lock (context.DirectGate)
                {
                    context.DirectRecords.Add(record);
                }
            });
        });

        using var ackSubscription = transport.SubscribeMessages(SyncMessageKinds.DirectAck, message =>
        {
            _ = Task.Run(async () => await direct.ApplyAckAsync(message, CancellationToken.None).ConfigureAwait(false));
        });

        var report = options.Role == ExchangeRole.Author
            ? await RunAuthorAsync(context, cancellationToken).ConfigureAwait(false)
            : await RunReaderAsync(context, cancellationToken).ConfigureAwait(false);

        report = report with
        {
            ElapsedMs = watch.ElapsedMilliseconds,
            DirectSeen = context.DirectSeen,
            DirectRejected = context.DirectRejected,
        };

        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });

        if (!string.IsNullOrWhiteSpace(options.ReportPath))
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

    /// <summary>Автор канала: публикует новости, ждёт комментарий и личное сообщение.</summary>
    private static async Task<ExchangeReport> RunAuthorAsync(ExchangeContext context, CancellationToken cancellationToken)
    {
        var options = context.Options;
        var store = context.Store;
        var transport = context.Transport;
        var channelId = context.Identity.ChannelId;

        transport.SubscribeChannel(channelId);

        // Самодостаточное приглашение в канал: читатель войдёт по нему (§8.1).
        var invite = await new CreateChannelInvite(store, context.Vault, context.Signer, context.Clock)
            .RunAsync(channelId, [transport.ListenAddress], cancellationToken: cancellationToken).ConfigureAwait(false);

        if (invite is null)
        {
            return ExchangeReport.Failed("Приглашение в канал не создано.");
        }

        await File.WriteAllTextAsync(
            Path.Combine(options.ExchangeDirectory, ExchangeOptions.InviteFileName),
            invite.ToUri(),
            cancellationToken).ConfigureAwait(false);

        // Читатель присылает адрес и блок публичного ключа: как при приглашении автора (AU-03).
        var peerAddress = await WaitForFileAsync(
            Path.Combine(options.ExchangeDirectory, ExchangeOptions.PeerFileName),
            options.TimeoutSeconds,
            cancellationToken).ConfigureAwait(false);
        transport.AddPeer(peerAddress);

        var peerKeyText = await WaitForFileAsync(
            Path.Combine(options.ExchangeDirectory, ExchangeOptions.PeerKeyFileName),
            options.TimeoutSeconds,
            cancellationToken).ConfigureAwait(false);

        var peerBlock = PublicKeyBlock.Parse(peerKeyText);
        if (peerBlock is null)
        {
            return ExchangeReport.Failed("Блок публичного ключа читателя не разобран.");
        }

        // Читатель становится автором канала вместе с ключом X25519 (AU-02, DM-02).
        var roster = await new ManageAuthors(store, context.Vault, context.Signer, context.Clock, transport)
            .AddAuthorAsync(channelId, peerBlock.Fingerprint, peerBlock.X25519PublicKey, ManifestRoles.Author, cancellationToken)
            .ConfigureAwait(false);

        if (!roster.Applied)
        {
            return ExchangeReport.Failed("Читатель не включён в состав авторов: " + roster.Error);
        }

        // Манифест новой эпохи уходит в сеть: без него читатель не примет наши новости (AU-04).
        await new PublishManifest(store, context.Vault, context.Signer, context.Clock, transport)
            .RunAsync(channelId, cancellationToken).ConfigureAwait(false);

        // Топик личного диалога: обе стороны подписываются на него заранее (§5.9).
        transport.SubscribeTopic(DirectMessageTopic.For(context.Identity.Fingerprint, peerBlock.Fingerprint));

        // Читатель ждёт этого файла, прежде чем отправить первое личное сообщение:
        // конверт, отправленный до подписки, до адресата не доходит.
        await File.WriteAllTextAsync(
            Path.Combine(options.ExchangeDirectory, ExchangeOptions.AuthorReadyFileName),
            "готово",
            cancellationToken).ConfigureAwait(false);

        // Ждём, пока читатель применит новый состав: иначе новости придут в старой эпохе.
        await WaitForFileAsync(
            Path.Combine(options.ExchangeDirectory, ExchangeOptions.ReadyFileName),
            options.TimeoutSeconds,
            cancellationToken).ConfigureAwait(false);

        var post = await new PublishTextPost(store, context.Vault, context.Signer, context.Clock)
            .RunInChannelAsync(AuthorPostText, channelId, cancellationToken).ConfigureAwait(false);

        var mediaPost = await new PublishMediaPost(
                store,
                context.Vault,
                context.Signer,
                context.Clock,
                new SkiaMediaPipeline(),
                context.Media)
            .RunAsync(AuthorMediaText, [DemoImageFactory.CreateSamplePng()], cancellationToken).ConfigureAwait(false);

        if (!mediaPost.Published)
        {
            return ExchangeReport.Failed("Фото не опубликовано: " + mediaPost.Error);
        }

        await new PublishComment(store, context.Vault, context.Signer, context.Clock)
            .RunInChannelAsync(post.Id, AuthorCommentText, channelId, cancellationToken).ConfigureAwait(false);

        var readComments = new ReadComments(store);
        var deadline = DateTime.UtcNow.AddSeconds(options.TimeoutSeconds);
        var accepted = 0;
        var rejected = 0;
        var commentReceived = false;
        var directReceived = false;
        var directSent = false;
        var directSends = 0;
        var nextDirect = DateTime.UtcNow;

        // Выходим, когда обмен состоялся: комментарий и личное сообщение получены,
        // а своё личное сообщение читателю отправлено.
        while (DateTime.UtcNow < deadline && !(commentReceived && directReceived && directSent))
        {
            var syncReport = await context.Sync.RunAsync(cancellationToken).ConfigureAwait(false);
            accepted += syncReport.Accepted;
            rejected += syncReport.Rejected;

            await context.Sync.PublishLocalAsync(cancellationToken).ConfigureAwait(false);

            var comments = await readComments.RunAsync(channelId, post.Id, cancellationToken).ConfigureAwait(false);
            commentReceived = comments.Any(item => string.Equals(item.Text, ReaderCommentText, StringComparison.Ordinal));

            lock (context.DirectGate)
            {
                directReceived = context.DirectRecords.Any(item =>
                    string.Equals(item.Text, ReaderDirectText, StringComparison.Ordinal));
            }

            // Своё личное сообщение читателю: повторяем, пока ответ не пришёл —
            // читатель мог не подписаться на топик диалога в момент отправки.
            if (directSends < 3 && DateTime.UtcNow >= nextDirect)
            {
                nextDirect = DateTime.UtcNow.AddSeconds(5);
                try
                {
                    await context.Direct
                        .SendAsync(peerBlock.Fingerprint, peerBlock.X25519PublicKey, channelId, AuthorDirectText, cancellationToken)
                        .ConfigureAwait(false);
                    directSent = true;
                    directSends++;
                }
                catch (InvalidOperationException)
                {
                    // Ключ получателя неизвестен: читатель ещё не применил состав авторов.
                }
            }

            await Task.Delay(300, cancellationToken).ConfigureAwait(false);
        }

        return new ExchangeReport
        {
            Role = "author",
            ChannelId = channelId,
            PeerId = transport.PeerId,
            Ok = commentReceived && directReceived,
            PostPublished = true,
            MediaPublished = true,
            MediaSha256 = mediaPost.Attachments?[0].Sha256 ?? string.Empty,
            MediaBytes = mediaPost.Attachments?[0].Size ?? 0,
            CommentPublished = true,
            CommentReceived = commentReceived,
            DirectMessageSent = directSent,
            DirectMessageReceived = directReceived,
            AcceptedEvents = accepted,
            RejectedEvents = rejected,
        };
    }

    /// <summary>Читатель: входит по приглашению, получает ленту и отвечает.</summary>
    private static async Task<ExchangeReport> RunReaderAsync(ExchangeContext context, CancellationToken cancellationToken)
    {
        var options = context.Options;
        var store = context.Store;
        var transport = context.Transport;

        // Приглашение автора: по нему входим в канал (§8.1).
        var inviteText = await WaitForFileAsync(
            Path.Combine(options.ExchangeDirectory, ExchangeOptions.InviteFileName),
            options.TimeoutSeconds,
            cancellationToken).ConfigureAwait(false);

        var accepted = await new AcceptInvite(store, context.Signer, context.Clock, context.Vault, transport)
            .RunAsync(inviteText, cancellationToken).ConfigureAwait(false);

        if (!accepted.Accepted || string.IsNullOrEmpty(accepted.ChannelId))
        {
            return ExchangeReport.Failed("Приглашение не принято: " + accepted.Error);
        }

        var channelId = accepted.ChannelId;
        transport.SubscribeChannel(channelId);

        // Адрес и блок публичного ключа — автору: так владелец узнаёт ключи устройства.
        await File.WriteAllTextAsync(
            Path.Combine(options.ExchangeDirectory, ExchangeOptions.PeerFileName),
            transport.ListenAddress,
            cancellationToken).ConfigureAwait(false);

        await File.WriteAllTextAsync(
            Path.Combine(options.ExchangeDirectory, ExchangeOptions.PeerKeyFileName),
            PublicKeyBlock.Describe(context.Identity.Fingerprint, context.Identity.Keys.X25519PublicKey),
            cancellationToken).ConfigureAwait(false);

        var feed = new ReadFeed(store);
        var readComments = new ReadComments(store);
        var deadline = DateTime.UtcNow.AddSeconds(options.TimeoutSeconds);
        var acceptedEvents = 0;
        var rejectedEvents = 0;
        var readyWritten = false;
        var authorReady = false;
        var commentPublished = false;
        var directSent = false;
        var directReceived = false;
        var mediaFetched = false;
        var mediaSha256 = string.Empty;
        long mediaBytes = 0;
        var postId = string.Empty;
        var mediaPostSeen = false;
        var authorCommentSeen = false;
        Task<MediaFetchResult>? fetchTask = null;
        MediaAttachment? fetchAttachment = null;

        // Выходим, когда обмен состоялся: новость и фото получены, комментарий
        // опубликован и виден, личные сообщения отправлены и получены.
        while (DateTime.UtcNow < deadline
               && !(postId.Length > 0
                   && mediaFetched
                   && commentPublished
                   && authorCommentSeen
                   && directSent
                   && directReceived))
        {
            var syncReport = await context.Sync.RunAsync(cancellationToken).ConfigureAwait(false);
            acceptedEvents += syncReport.Accepted;
            rejectedEvents += syncReport.Rejected;

            var manifest = await store.LoadManifestAsync(channelId, cancellationToken).ConfigureAwait(false);
            var authorEd25519 = manifest?.Owner.Ed25519PublicKey ?? string.Empty;
            var authorX25519 = manifest?.Owner.X25519PublicKey ?? string.Empty;

            // Новый состав авторов применён: теперь можно комментировать и отвечать (AU-02).
            var inRoster = manifest is not null
                && manifest.Authors.Any(item => string.Equals(item.Ed25519PublicKey, context.Identity.Fingerprint, StringComparison.Ordinal));

            if (!readyWritten && inRoster)
            {
                readyWritten = true;
                await File.WriteAllTextAsync(
                    Path.Combine(options.ExchangeDirectory, ExchangeOptions.ReadyFileName),
                    manifest!.Epoch.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    cancellationToken).ConfigureAwait(false);
            }

            // Автор подписан на топик диалога: только теперь конверт до него дойдёт (§5.9).
            if (!authorReady && File.Exists(Path.Combine(options.ExchangeDirectory, ExchangeOptions.AuthorReadyFileName)))
            {
                authorReady = true;
            }

            var items = await feed.RunAsync(channelId, cancellationToken).ConfigureAwait(false);
            var post = items.FirstOrDefault(item => string.Equals(item.Text, AuthorPostText, StringComparison.Ordinal));
            var mediaPost = items.FirstOrDefault(item => string.Equals(item.Text, AuthorMediaText, StringComparison.Ordinal));

            if (post is not null)
            {
                postId = post.EventId;
            }

            if (mediaPost is not null)
            {
                mediaPostSeen = true;
            }

            // Комментарий автора к его новости виден в ленте (CM-01).
            if (postId.Length > 0)
            {
                var comments = await readComments.RunAsync(channelId, postId, cancellationToken).ConfigureAwait(false);
                authorCommentSeen = comments.Any(item => string.Equals(item.Text, AuthorCommentText, StringComparison.Ordinal));
            }

            // Медиа: файл берётся у пиров по описанию раздачи из подписанного события (§8.5).
            if (mediaPost is not null && fetchTask is null && mediaPost.Media is { Count: > 0 })
            {
                fetchAttachment = mediaPost.Media[0];
                fetchTask = Task.Run(
                    async () => await context.Media
                        .FetchAttachmentAsync(channelId, fetchAttachment, cancellationToken)
                        .ConfigureAwait(false));
            }

            if (fetchTask is not null && fetchTask.IsCompleted)
            {
                var fetch = fetchTask.Result;
                fetchTask = null;

                if (fetch.Received && fetch.Content is not null && fetchAttachment is not null)
                {
                    mediaSha256 = Hashing.Sha256Hex(fetch.Content);
                    mediaBytes = fetch.Content.LongLength;

                    // Хеш файла сверяется с подписанным значением из события (AC-03).
                    mediaFetched = string.Equals(mediaSha256, fetchAttachment.Sha256, StringComparison.Ordinal);
                }
            }

            // Комментарий читателя к новости автора (CM-02).
            if (!commentPublished && postId.Length > 0 && inRoster)
            {
                try
                {
                    await new PublishComment(store, context.Vault, context.Signer, context.Clock)
                        .RunInChannelAsync(postId, ReaderCommentText, channelId, cancellationToken).ConfigureAwait(false);
                    commentPublished = true;
                }
                catch (InvalidOperationException)
                {
                    // Состав авторов ещё не применён: повторим в следующем проходе.
                }
            }

            // Личное сообщение автору: конверт шифруется его ключом X25519 (DM-02).
            if (!directSent && authorReady && authorEd25519.Length > 0 && authorX25519.Length > 0)
            {
                transport.SubscribeTopic(DirectMessageTopic.For(context.Identity.Fingerprint, authorEd25519));

                try
                {
                    await context.Direct
                        .SendAsync(authorEd25519, authorX25519, channelId, ReaderDirectText, cancellationToken)
                        .ConfigureAwait(false);
                    directSent = true;
                }
                catch (InvalidOperationException)
                {
                    // Ключ получателя неизвестен: манифест ещё не принят.
                }
            }

            lock (context.DirectGate)
            {
                directReceived = context.DirectRecords.Any(item =>
                    string.Equals(item.Text, AuthorDirectText, StringComparison.Ordinal));
            }

            await context.Sync.PublishLocalAsync(cancellationToken).ConfigureAwait(false);

            await Task.Delay(300, cancellationToken).ConfigureAwait(false);
        }

        var ok = postId.Length > 0
            && mediaFetched
            && commentPublished
            && authorCommentSeen
            && directSent
            && directReceived;

        return new ExchangeReport
        {
            Role = "reader",
            ChannelId = channelId,
            PeerId = transport.PeerId,
            Ok = ok,
            PostReceived = postId.Length > 0,
            MediaPostReceived = mediaPostSeen,
            MediaFileReceived = mediaFetched,
            MediaSha256 = mediaSha256,
            MediaBytes = mediaBytes,
            CommentReceived = authorCommentSeen,
            CommentPublished = commentPublished,
            DirectMessageSent = directSent,
            DirectMessageReceived = directReceived,
            AcceptedEvents = acceptedEvents,
            RejectedEvents = rejectedEvents,
        };
    }

    /// <summary>Ожидание файла обмена: приглашение, адрес пира или блок ключа.</summary>
    private static async Task<string> WaitForFileAsync(string path, int timeoutSeconds, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (File.Exists(path))
            {
                var content = (await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false)).Trim();
                if (!string.IsNullOrEmpty(content))
                {
                    return content;
                }
            }

            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }

        throw new TimeoutException("Файл не появился за отведённое время: " + path);
    }

    /// <summary>Общие службы прогона.</summary>
    private sealed class ExchangeContext
    {
        public required ExchangeOptions Options { get; init; }

        public required LiteDbLocalStore Store { get; init; }

        public required SodiumEd25519Signer Signer { get; init; }

        public required SodiumIdentityVault Vault { get; init; }

        public required SystemClock Clock { get; init; }

        public required LibP2pSyncTransport Transport { get; init; }

        public required Identity Identity { get; init; }

        public required FileMediaCache Cache { get; init; }

        public required MediaExchange Media { get; init; }

        public required SyncChannelEvents Sync { get; init; }

        public required DirectMessaging Direct { get; init; }

        /// <summary>Принятые личные сообщения.</summary>
        public List<DirectMessageRecord> DirectRecords { get; } = [];

        /// <summary>Защита списка личных сообщений.</summary>
        public object DirectGate { get; } = new();

        /// <summary>Сколько конвертов пришло в сеть.</summary>
        public int DirectSeen;

        /// <summary>Сколько конвертов отклонено при разборе.</summary>
        public int DirectRejected;
    }
}

/// <summary>Отчёт о сквозном прогоне обмена.</summary>
internal sealed record ExchangeReport
{
    /// <summary>Роль стороны прогона: автор или читатель.</summary>
    public string Role { get; init; } = string.Empty;

    /// <summary>Прогон прошёл: все проверки выполнены.</summary>
    public bool Ok { get; init; }

    /// <summary>Причина неудачи, если прогон не прошёл.</summary>
    public string? Error { get; init; }

    /// <summary>Идентификатор узла в сети libp2p.</summary>
    public string PeerId { get; init; } = string.Empty;

    /// <summary>Канал, в котором шёл обмен.</summary>
    public string ChannelId { get; init; } = string.Empty;

    /// <summary>Новость опубликована автором.</summary>
    public bool PostPublished { get; init; }

    /// <summary>Новость получена читателем.</summary>
    public bool PostReceived { get; init; }

    /// <summary>Новость с фото опубликована автором.</summary>
    public bool MediaPublished { get; init; }

    /// <summary>Новость с фото получена читателем.</summary>
    public bool MediaPostReceived { get; init; }

    /// <summary>Файл получен по P2P и хеш совпал с подписанным.</summary>
    public bool MediaFileReceived { get; init; }

    /// <summary>Хеш полученного файла.</summary>
    public string MediaSha256 { get; init; } = string.Empty;

    /// <summary>Размер полученного файла, байт.</summary>
    public long MediaBytes { get; init; }

    /// <summary>Комментарий опубликован.</summary>
    public bool CommentPublished { get; init; }

    /// <summary>Комментарий получен.</summary>
    public bool CommentReceived { get; init; }

    /// <summary>Личное сообщение отправлено.</summary>
    public bool DirectMessageSent { get; init; }

    /// <summary>Личное сообщение получено и расшифровано.</summary>
    public bool DirectMessageReceived { get; init; }

    /// <summary>Принятые события из сети.</summary>
    public int AcceptedEvents { get; init; }

    /// <summary>Отклонённые события из сети.</summary>
    public int RejectedEvents { get; init; }

    /// <summary>Конверты, пришедшие в сеть.</summary>
    public int DirectSeen { get; init; }

    /// <summary>Конверты, отклонённые при разборе.</summary>
    public int DirectRejected { get; init; }

    /// <summary>Время прогона, мс.</summary>
    public long ElapsedMs { get; init; }

    /// <summary>Отчёт о неудаче.</summary>
    public static ExchangeReport Failed(string error) => new() { Ok = false, Error = error };
}
