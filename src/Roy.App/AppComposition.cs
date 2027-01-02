using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Calls;
using Roy.Infrastructure.Calls;
using Roy.Infrastructure.Crypto;
using Roy.Infrastructure.Media;
using Roy.Infrastructure.Security;
using Roy.Infrastructure.Spelling;
using Roy.Infrastructure.Storage;
using Roy.Infrastructure.Sync;
using Roy.Infrastructure.Time;
using Roy.Platform.Abstractions;
using Roy.Ui.FilePicker;
using Roy.Ui.ViewModels;

namespace Roy.App;

/// <summary>
/// Общая сборка приложения для всех платформ (§10.5). Платформенная голова
/// передаёт свои возможности, а всё остальное — хранилище, сеть, плеер, экраны —
/// у них общее и не зависит от операционной системы.
/// </summary>
public static class AppComposition
{
    /// <summary>Собирает главное окно приложения для указанной платформы.</summary>
    public static MainWindowViewModel CreateMainWindowViewModel(PlatformServices services)
    {
        ArgumentNullException.ThrowIfNull(services);

        var paths = services.Paths;

        // Каталог данных ОС бывает закрыт для записи (защита папок, антивирус, read-only
        // профиль). Тогда клиент работает с запасным каталогом и говорит об этом в интерфейсе.
        if (!string.IsNullOrWhiteSpace(services.DataRootNotice))
        {
            Roy.Ui.StartupOptions.DataRootNotice = services.DataRootNotice;
        }

        var secrets = services.Secrets;
        var store = new LiteDbLocalStore(paths.DatabasePath);
        var signer = new SodiumEd25519Signer();
        var keys = new SodiumKeyGenerator();
        var vault = new SodiumIdentityVault(keys, secrets, store);
        var clock = new SystemClock();

        // Сеть libp2p с gossipsub (§5.5, §8.2). Код приложения работает через ISyncTransport,
        // поэтому смена транспорта не затрагивает прикладной слой.
        var transport = new LibP2pSyncTransport(
            listenPort: Roy.Ui.StartupOptions.ListenPort ?? 0,
            listenHost: "0.0.0.0",
            advertisedHost: Roy.Ui.StartupOptions.AdvertisedHost ?? AdvertisedHost());

        var blocks = new BlockChannel(store, clock);
        var bootstrap = new BootstrapIdentity(vault, store, signer, clock);
        var feed = new ReadFeed(store);
        var publish = new PublishTextPost(store, vault, signer, clock);
        var acceptInvite = new AcceptInvite(store, signer, clock, vault, transport);
        var unsubscribe = new UnsubscribeChannel(store);
        var publishComment = new PublishComment(store, vault, signer, clock);
        var readComments = new ReadComments(store);
        var publishManifest = new PublishManifest(store, vault, signer, clock, transport);

        // Медиа-конвейер (PoC этапа 0, §5.7–§5.8): конвертация, валидация, кэш и публикация.
        var mediaConverter = new SkiaMediaPipeline();
        var mediaCache = new FileMediaCache(paths.CacheDirectory, clock);

        // Рой раздачи BitTorrent v2: байты идут между пирами, а libp2p-топик несёт
        // только объявление раздачи с адресом пира (§4.2).
        var swarm = new MonoTorrentSwarm(
            Path.Combine(paths.RootDirectory, "swarm"),
            Roy.Ui.StartupOptions.AdvertisedHost ?? AdvertisedHost());

        // Политика хранилища: лимит кэша, вытеснение и переключатели передач (MD-04…MD-06).
        var mediaPolicy = new MediaPolicyEngine(
            mediaCache,
            store,
            services.Storage,
            services.Network,
            services.Power,
            swarm);

        // Раздача медиа по P2P: куски у пиров, файл проверяется и попадает в кэш (§5.7, §8.5).
        var mediaExchange = new MediaExchange(mediaCache, transport, swarm, mediaPolicy);

        // Правка кадра фотографии: кадрирование, поворот и масштаб (ME-01…ME-05).
        var photoEditor = new SkiaPhotoEditor();

        // Конвейер видео: исходник всегда перекодируется в WebM — VP9 и Opus (§5.7).
        var videoPipeline = new WebmVideoPipeline();

        var publishMedia = new PublishMediaPost(store, vault, signer, clock, mediaConverter, mediaExchange, photoEditor, videoPipeline);

        // Обложка канала: отдельное событие channel.cover (§5.11, экран 06).
        var publishCover = new PublishChannelCover(store, vault, signer, clock, mediaConverter, mediaExchange);

        var sync = new SyncChannelEvents(store, transport, signer, clock, transport, new JournalSegments(store, signer), publishManifest, mediaExchange, mediaPolicy);
        var network = new NetworkBootstrap(transport, store, publishManifest, sync);
        var manageAuthors = new ManageAuthors(store, vault, signer, clock, transport, blocks);
        var createAuthorInvite = new CreateAuthorInvite(store, vault, signer, clock, transport);
        var exportIdentity = new ExportIdentity(vault, signer, clock);
        var importIdentity = new ImportIdentity(vault, signer);

        MainWindowViewModel? shell = null;

        // Проверка орфографии офлайн: словарь Hunspell ru_RU (§6.11, SP-01).
        // На настольной ОС словарь лежит рядом с программой, на телефоне —
        // распаковывается из ресурсов сборки.
        // Пользовательский словарь (P1, §7.2): имена и термины, которые не опечатки.
        var userWords = new UserSpellDictionary(store);

        var spellChecker = new HunspellSpellChecker(
            Path.Combine(AppContext.BaseDirectory, "Spelling"),
            paths.CacheDirectory,
            userWords);
        _ = spellChecker.EnsureLoadedAsync();

        var comments = new CommentsViewModel(
            readComments,
            publishComment,
            spellChecker,
            () => shell?.BackToFeed(),
            userWords);
        var channels = new ChannelsViewModel(
            acceptInvite,
            unsubscribe,
            feed,
            createAuthorInvite,
            manageAuthors,
            blocks,
            store,
            vault,
            () => shell?.BackToFeed(),
            channelId => shell?.OpenChannelCommand.Execute(channelId));
        var team = new TeamViewModel(store, vault, createAuthorInvite, () => shell?.BackToFeed());
        var identity = new IdentityViewModel(exportIdentity, importIdentity, vault, () => shell?.BackToFeed());
        var mediaPipelineView = new MediaPipelineViewModel(
            mediaConverter,
            publishMedia,
            () => DemoImageFactory.CreateSamplePng());
        var storageView = new StorageViewModel(mediaPolicy, mediaCache);

        // Экраны «Канал» (06) и «Заблокированные» (10) по макетам design/.
        var channelView = new ChannelViewModel(
            store,
            vault,
            feed,
            unsubscribe,
            blocks,
            mediaPolicy,
            onWrite: author => shell?.OpenChatAsync(author) ?? Task.CompletedTask,
            onClose: () => shell?.BackToFeed(),
            publishCover: publishCover,
            cache: mediaCache,
            picker: new AvaloniaFilePicker());
        var blockedView = new BlockedViewModel(store, blocks, mediaPolicy, () => shell?.BackToFeed());

        // Личные сообщения (§5.9, DM-01…DM-08): конверт шифруется X25519 для получателя
        // и подписывается Ed25519. Собственная криптография не используется.
        var directCrypto = new SodiumDirectMessageCrypto();
        var directMessaging = new DirectMessaging(store, vault, signer, directCrypto, transport, clock);
        var directHub = new DirectMessageHub(directMessaging, transport);
        var chatView = new ChatViewModel(
            directMessaging,
            transport,
            directHub,
            vault,
            () => shell?.BackToFeed());

        // Звонок 1:1: два медиа-слота, сигналинг по P2P-каналу (§5.10, CA-01…CA-08).
        var callAuthenticator = new CallSignalAuthenticator(vault, signer, store, store);
        var ice = CallIceSettings.Parse(Roy.Ui.StartupOptions.IceServers, out _);

        // Настройки звонков (ST-01, CA-05, CA-10): адреса TURN из интерфейса и режим релея.
        // Сервис звонка читает их перед каждым звонком, поэтому смена TURN не требует перезапуска.
        var callSettings = new CallSettingsService(store, ice);

        var calls = new P2PCallService(
            transport,
            store,
            store,
            callAuthenticator,
            services.Camera,
            services.Microphone,
            services.Speaker,
            tracePath: Roy.Ui.StartupOptions.CallTracePath,
            ice: ice,
            permissions: services.Permissions,
            iceProvider: callSettings);

        // Фоновый режим — общий источник истины для экранов «Фон» и «Звонок» (CA-06).
        var backgroundMode = new BackgroundMode(store, services.BackgroundRunner, services.AutoStart);

        // Состояние фоновой работы в трее и уведомлениях (ST-02, ST-03): пользователь
        // видит, что приложение раздаёт, что ждёт сеть или зарядку и что готово к звонкам.
        var backgroundStatus = new BackgroundStatusReporter(
            mediaPolicy,
            backgroundMode,
            services.Tray,
            services.Notifier);

        backgroundStatus.Start();

        var callView = new CallViewModel(
            calls,
            store,
            store,
            services.Camera,
            services.Microphone,
            services.Notifier,
            callSettings,
            backgroundMode);

        // Сведения о приватности (ST-01, §10.4): каталог данных и действующие внешние сервисы.
        var privacyView = new PrivacyViewModel(paths.RootDirectory, callSettings);

        // Встроенный WebM-плеер ленты (§5.8, PL-01): свой декодер VP9 и Opus,
        // звук выводится на устройство, внешний плеер не открывается.
        var playerSource = new AppWebmPlayerSource(
            mediaCache,
            new Vp9VideoDecoder(),
            new OpusAudioDecoder(),
            services.Speaker,
            clock,
            mediaExchange);

        // Демонстрационный ролик для встроенного плеера (--screen=player).
        var demoMediaId = "demo-player";
        mediaCache.SaveFile(demoMediaId, DemoVideoFactory.CreateSampleWebm());
        var demoPlayer = new WebmPlayerViewModel(
            new WebmPlayer(new Vp9VideoDecoder(), clock, new OpusAudioDecoder(), services.Speaker),
            () =>
            {
                var path = mediaCache.FilePath(demoMediaId);
                return path is null ? null : new FileMediaPlaybackSource(path);
            },
            verified: true,
            title: "Демонстрационный ролик");

        var feedViewModel = new FeedViewModel(
            feed,
            async (channelId, postId, postText, allowComments) =>
            {
                await comments.OpenAsync(channelId, postId, postText, allowComments).ConfigureAwait(true);
                shell?.ShowComments();
            },
            playerSource.Create);

        var composeViewModel = new ComposeViewModel(
            publish,
            spellChecker,
            async () => await feedViewModel.RefreshAsync().ConfigureAwait(true),
            () => shell?.BackToFeed(),
            publishMedia,
            new AvaloniaFilePicker(),
            userWords);

        shell = new MainWindowViewModel(
            bootstrap,
            feedViewModel,
            composeViewModel,
            comments,
            channels,
            team,
            identity,
            mediaPipelineView,
            callView,
            storageView,
            new BackgroundViewModel(backgroundMode, mediaPolicy),
            channelView,
            blockedView,
            chatView,
            demoPlayer,
            privacyView,
            calls,
            sync,
            network,
            new AppChannelListSource(store),
            directMessaging,
            services.Tray,
            backgroundStatus,
            demoCoverImage: () => DemoImageFactory.CreateSamplePng(1200, 400),
            demoVideo: () => DemoVideoFactory.CreateSampleWebm(640, 360, 60));

        return shell;
    }

    /// <summary>
    /// Адрес, который объявляется в инвайтах: адрес в локальной сети, иначе — loopback.
    /// Инвайт самодостаточен, поэтому адрес должен быть достижим для второй стороны (§8.1).
    /// </summary>
    private static string AdvertisedHost()
    {
        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up
                    || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                foreach (var unicast in adapter.GetIPProperties().UnicastAddresses)
                {
                    var address = unicast.Address;
                    if (address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address))
                    {
                        return address.ToString();
                    }
                }
            }
        }
        catch (Exception)
        {
            // Определение адреса не должно мешать запуску приложения.
        }

        return "127.0.0.1";
    }
}

/// <summary>Список каналов для навигации широкой раскладки (§9.6).</summary>
internal sealed class AppChannelListSource : IChannelListSource
{
    private readonly ILocalStore _store;

    public AppChannelListSource(ILocalStore store) => _store = store;

    public async Task<IReadOnlyList<ChannelNavItem>> ListAsync()
    {
        var result = new List<ChannelNavItem>();

        foreach (var channelId in await _store.LoadSubscribedChannelsAsync().ConfigureAwait(false))
        {
            var manifest = await _store.LoadManifestAsync(channelId).ConfigureAwait(false);
            result.Add(new ChannelNavItem(channelId, manifest?.Name ?? channelId));
        }

        return result;
    }
}
