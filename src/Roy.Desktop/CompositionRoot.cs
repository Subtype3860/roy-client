using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Roy.Application.Abstractions;
using Roy.Core.Calls;
using Roy.Application.UseCases;
using Roy.Infrastructure.Crypto;
using Roy.Infrastructure.Calls;
using Roy.Platform.Abstractions;
using Roy.Infrastructure.Media;
using Roy.Infrastructure.Security;
using Roy.Infrastructure.Spelling;
using Roy.Infrastructure.Storage;
using Roy.Infrastructure.Sync;
using Roy.Infrastructure.Time;
using Roy.Platform.Desktop;
using Roy.Ui.ViewModels;

namespace Roy.Desktop;

/// <summary>Сборка графа зависимостей для настольной головы.</summary>
internal static class CompositionRoot
{
    public static MainWindowViewModel CreateMainWindowViewModel()
    {
        var paths = new DesktopAppPaths();

        // Каталог данных ОС бывает закрыт для записи (защита папок, антивирус, read-only
        // профиль). Тогда клиент работает с запасным каталогом и говорит об этом в интерфейсе.
        if (paths.UsedFallback)
        {
            Roy.Ui.StartupOptions.DataRootNotice = $"данные в запасном каталоге: {paths.RootDirectory}";
        }

        var secrets = DesktopSecretStore.Create(paths.DataDirectory);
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
        var sync = new SyncChannelEvents(store, transport, signer, clock, transport, new JournalSegments(store, signer));
        var publishManifest = new PublishManifest(store, vault, signer, clock, transport);
        var network = new NetworkBootstrap(transport, store, publishManifest, sync);
        var manageAuthors = new ManageAuthors(store, vault, signer, clock, transport, blocks);
        var createAuthorInvite = new CreateAuthorInvite(store, vault, signer, clock, transport);
        var exportIdentity = new ExportIdentity(vault, signer, clock);
        var importIdentity = new ImportIdentity(vault, signer);

        // Медиа-конвейер (PoC этапа 0, §5.7–§5.8): конвертация, валидация, кэш и публикация.
        var mediaConverter = new SkiaMediaPipeline();
        var mediaCache = new FileMediaCache(paths.DataDirectory, clock);
        var publishMedia = new PublishMediaPost(store, vault, signer, clock, mediaConverter);

        // Политика хранилища: лимит кэша, вытеснение и переключатели передач (MD-04…MD-06).
        var deviceStorage = new DesktopDeviceStorage(paths.DataDirectory);
        var mediaPolicy = new MediaPolicyEngine(
            mediaCache,
            store,
            deviceStorage,
            new DesktopNetworkConditions(),
            new DesktopPowerConditions());

        MainWindowViewModel? shell = null;

        // Проверка орфографии офлайн: словарь Hunspell ru_RU из ресурсов сборки (§6.11, SP-01).
        var spellChecker = new HunspellSpellChecker(Path.Combine(AppContext.BaseDirectory, "Spelling"));
        _ = spellChecker.EnsureLoadedAsync();

        var comments = new CommentsViewModel(readComments, publishComment, spellChecker, () => shell?.BackToFeed());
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

        // Трей и системные уведомления (CA-06, ST-02, §4.3): на Windows значок
        // в трее и всплывающие сообщения, на других платформах — честная заглушка.
        ITrayIcon tray;
        ISystemNotifier notifier;

        if (OperatingSystem.IsWindows())
        {
            var windowsTray = new WindowsTrayService();
            tray = windowsTray;
            notifier = windowsTray;
        }
        else
        {
            var emptyTray = new NullTrayService();
            tray = emptyTray;
            notifier = emptyTray;
        }

        // Фоновый режим: трей и автозапуск включаются только по явному действию
        // пользователя, по умолчанию выключены (CA-06, Q-09).
        var backgroundRunner = new DesktopBackgroundRunner(tray);
        var autoStart = new WindowsAutoStartService();
        var backgroundMode = new BackgroundMode(store, backgroundRunner, autoStart);
        var backgroundView = new BackgroundViewModel(backgroundMode);

        // Экраны «Канал» (06) и «Заблокированные» (10) по макетам design/.
        var channelView = new ChannelViewModel(
            store,
            vault,
            feed,
            unsubscribe,
            blocks,
            mediaPolicy,
            onWrite: author => shell?.OpenChatAsync(author) ?? Task.CompletedTask,
            onClose: () => shell?.BackToFeed());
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

        // Модули захвата и вывода: платформенные адаптеры с запасными источниками (§4.2, §4.3).
        var camera = CreateCamera();
        var microphone = CreateMicrophone();
        var speaker = CreateSpeaker();

        // Звонок 1:1: два медиа-слота, сигналинг по P2P-каналу (§5.10, CA-01…CA-08).
        var callAuthenticator = new CallSignalAuthenticator(vault, signer, store);
        var ice = CallIceSettings.Parse(Roy.Ui.StartupOptions.IceServers, out _);

        var calls = new P2PCallService(
            transport,
            store,
            store,
            callAuthenticator,
            camera,
            microphone,
            speaker,
            tracePath: Roy.Ui.StartupOptions.CallTracePath,
            ice: ice);
        var callView = new CallViewModel(calls, store, store, camera, microphone, notifier);

        // Встроенный WebM-плеер ленты (§5.8, PL-01): свой декодер VP9 и Opus,
        // звук выводится на устройство, внешний плеер не открывается.
        var playerSource = new DesktopWebmPlayerSource(
            mediaCache,
            new Vp9VideoDecoder(),
            new OpusAudioDecoder(),
            CreateSpeaker(),
            clock);

        // Демонстрационный ролик для встроенного плеера (--screen=player).
        var demoMediaId = "demo-player";
        mediaCache.SaveFile(demoMediaId, DemoVideoFactory.CreateSampleWebm());
        var demoPlayer = new WebmPlayerViewModel(
            new WebmPlayer(new Vp9VideoDecoder(), clock, new OpusAudioDecoder(), CreateSpeaker()),
            () =>
            {
                var path = mediaCache.FilePath(demoMediaId);
                return path is null ? null : new FileMediaPlaybackSource(path);
            },
            verified: true,
            title: "Демонстрационный ролик");

        var feedViewModel = new FeedViewModel(
            feed,
            async (channelId, postId, postText) =>
            {
                await comments.OpenAsync(channelId, postId, postText).ConfigureAwait(true);
                shell?.ShowComments();
            },
            playerSource.Create);

        var composeViewModel = new ComposeViewModel(
            publish,
            spellChecker,
            async () => await feedViewModel.RefreshAsync().ConfigureAwait(true),
            () => shell?.BackToFeed());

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
            backgroundView,
            channelView,
            blockedView,
            chatView,
            demoPlayer,
            calls,
            sync,
            network,
            new DesktopChannelListSource(store),
            directMessaging,
            tray);
        return shell;
    }

    /// <summary>
    /// Камера: устройство Windows, иначе — тестовый узор.
    /// Найденное устройство дополнительно страхуется откатом на тестовый узор:
    /// если система не даёт камеру открыть, об этом прямо сообщается в следе
    /// и в интерфейсе, а не выдаётся узор за живую картинку (CA-08).
    /// </summary>
    private static ICameraCapture CreateCamera()
    {
        if (OperatingSystem.IsWindows())
        {
            // Перечисление камер идёт в фоне, поэтому решение о запасном источнике
            // принимается при включении камеры, а не при запуске приложения.
            return new FallbackCameraCapture(
                new DesktopCameraCapture(),
                new SyntheticCameraCapture(640, 360, "Тестовый узор (камера не открылась)"));
        }

        return new SyntheticCameraCapture(640, 360);
    }

    /// <summary>Микрофон: устройство Windows, иначе — тестовый сигнал.</summary>
    private static IMicrophoneCapture CreateMicrophone()
    {
        if (OperatingSystem.IsWindows() && DesktopMicrophoneCapture.ProbeDevice())
        {
            return new DesktopMicrophoneCapture();
        }

        return new SyntheticMicrophoneCapture();
    }

    /// <summary>Вывод звука: устройство Windows, иначе — вывод без звука.</summary>
    private static IAudioPlayback CreateSpeaker()
    {
        if (OperatingSystem.IsWindows() && DesktopAudioPlayback.ProbeDevice())
        {
            return new DesktopAudioPlayback();
        }

        return new SilentAudioPlayback();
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
internal sealed class DesktopChannelListSource : IChannelListSource
{
    private readonly ILocalStore _store;

    public DesktopChannelListSource(ILocalStore store) => _store = store;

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
