using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Avalonia.Threading;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Platform.Abstractions;

namespace Roy.Ui.ViewModels;

public sealed partial class MainWindowViewModel : ViewModelBase
{
    private readonly BootstrapIdentity _bootstrap;
    private readonly SyncChannelEvents _sync;
    private readonly MediaExchange? _media;
    private readonly NetworkBootstrap _network;
    private readonly IChannelListSource _channels;
    private readonly ICallService _calls;
    private readonly DirectMessaging _direct;
    private readonly ITrayIcon? _tray;
    private readonly BackgroundStatusReporter? _backgroundStatus;
    private readonly Func<byte[]>? _demoCoverImage;
    private readonly Func<byte[]>? _demoVideo;

    /// <summary>Собственный отпечаток: им отличают себя от собеседников.</summary>
    private string _ownFingerprint = string.Empty;

    [ObservableProperty]
    private ViewModelBase _currentView;

    [ObservableProperty]
    private string _statusText = "Инициализация…";

    /// <summary>Левая навигация: средняя и широкая раскладка (§9.6).</summary>
    [ObservableProperty]
    private bool _showNavigation;

    /// <summary>Колонка списка каналов: широкая раскладка (§9.6).</summary>
    [ObservableProperty]
    private bool _showChannelList;

    /// <summary>Нижняя панель навигации: компактная раскладка (§9.6).</summary>
    [ObservableProperty]
    private bool _showBottomNavigation;

    [ObservableProperty]
    private ChannelNavItem? _selectedChannel;

    public MainWindowViewModel(
        BootstrapIdentity bootstrap,
        FeedViewModel feed,
        ComposeViewModel compose,
        CommentsViewModel comments,
        ChannelsViewModel channels,
        TeamViewModel team,
        IdentityViewModel identity,
        MediaPipelineViewModel mediaPipeline,
        CallViewModel call,
        StorageViewModel storage,
        BackgroundViewModel background,
        ChannelViewModel channel,
        BlockedViewModel blocked,
        ChatViewModel chat,
        WebmPlayerViewModel demoPlayer,
        PrivacyViewModel privacy,
        ICallService calls,
        SyncChannelEvents sync,
        NetworkBootstrap network,
        IChannelListSource channelList,
        DirectMessaging direct,
        ITrayIcon? tray = null,
        BackgroundStatusReporter? backgroundStatus = null,
        MediaExchange? media = null,
        Func<byte[]>? demoCoverImage = null,
        Func<byte[]>? demoVideo = null)
    {
        _tray = tray;
        _backgroundStatus = backgroundStatus;
        _media = media;
        _demoCoverImage = demoCoverImage;
        _demoVideo = demoVideo;
        _bootstrap = bootstrap;
        _sync = sync;
        _network = network;
        _channels = channelList;
        _calls = calls;
        _direct = direct;

        Feed = feed;
        Compose = compose;
        Comments = comments;
        Channels = channels;
        Team = team;
        Identity = identity;
        MediaPipeline = mediaPipeline;
        Call = call;
        Storage = storage;
        Background = background;
        Channel = channel;
        Blocked = blocked;
        Chat = chat;
        DemoPlayer = demoPlayer;
        Privacy = privacy;
        CurrentView = feed;

        if (_tray is not null)
        {
            _tray.OpenRequested += OnTrayOpenRequested;
            _tray.ExitRequested += OnTrayExitRequested;
        }
    }

    /// <summary>Значок в трее: события приходят из потока трея, решение — в потоке интерфейса.</summary>
    private void OnTrayOpenRequested() => Dispatcher.UIThread.Post(() => OpenWindowRequested?.Invoke());

    /// <summary>Выход из трея: событие приходит из потока трея.</summary>
    private void OnTrayExitRequested() => Dispatcher.UIThread.Post(() =>
    {
        // Проверка состояния фоновой работы больше не нужна: приложение завершается.
        _backgroundStatus?.Dispose();
        ExitRequested?.Invoke();
    });

    public FeedViewModel Feed { get; }

    public ComposeViewModel Compose { get; }

    public CommentsViewModel Comments { get; }

    public ChannelsViewModel Channels { get; }

    public TeamViewModel Team { get; }

    public IdentityViewModel Identity { get; }

    /// <summary>Проверка медиа-конвейера на устройстве (PoC этапа 0, §5.8).</summary>
    public MediaPipelineViewModel MediaPipeline { get; }

    /// <summary>Проверка WebRTC-стека и модуля захвата на устройстве (PoC этапа 0, §5.10).</summary>
    public CallViewModel Call { get; }

    /// <summary>Экран «Хранилище»: лимит кэша, занятое место и переключатели передач (ST-01, MD-11).</summary>
    public StorageViewModel Storage { get; }

    /// <summary>Экран «Фон»: трей, автозапуск и ограничения (ST-01, CA-06).</summary>
    public BackgroundViewModel Background { get; }

    /// <summary>Экран «Канал»: описание, авторы, новости и блокировка (экран 06, 09).</summary>
    public ChannelViewModel Channel { get; }

    /// <summary>Экран «Заблокированные»: скрытые каналы и разблокировка (экран 10).</summary>
    public BlockedViewModel Blocked { get; }

    /// <summary>Экран «Личное сообщение»: переписка с автором канала (экран 07, DM-01).</summary>
    public ChatViewModel Chat { get; }

    /// <summary>Демонстрационный ролик встроенного плеера (--screen=player).</summary>
    public WebmPlayerViewModel DemoPlayer { get; }

    /// <summary>Сведения о приватности: внешние сервисы и локальные данные (ST-01, §10.4).</summary>
    public PrivacyViewModel Privacy { get; }

    /// <summary>Подпись кнопки синхронизации: в компактной раскладке — коротко (§9.6).</summary>
    public string SyncButtonLabel => ShowNavigation ? "Синхронизация" : "⟳";

    partial void OnShowNavigationChanged(bool value) => OnPropertyChanged(nameof(SyncButtonLabel));

    /// <summary>Каналы для колонки списка в широкой раскладке.</summary>
    public ObservableCollection<ChannelNavItem> ChannelList { get; } = [];

    /// <summary>Пользователь открыл приложение из трея: окно нужно показать.</summary>
    public event Action? OpenWindowRequested;

    /// <summary>Пользователь попросил завершить приложение из трея.</summary>
    public event Action? ExitRequested;

    /// <summary>Первый запуск: личность, личный канал, сеть, затем лента (ID-01, AC-01).</summary>
    public async Task InitializeAsync()
    {
        var result = await _bootstrap.RunAsync().ConfigureAwait(true);

        Feed.MyChannelId = result.Identity.ChannelId;
        _ownFingerprint = result.Identity.Fingerprint;

        // Сеть libp2p: узел, подписки на топики, публикация манифеста (AU-08, §8.2).
        var network = await _network.RunAsync().ConfigureAwait(true);
        _network.StartKeepAlive();

        // Адрес узла записывается в файл: второй экземпляр подключается по нему (§8.1).
        if (!string.IsNullOrWhiteSpace(StartupOptions.ExportAddressPath)
            && !string.IsNullOrWhiteSpace(network.ListenAddress))
        {
            var directory = Path.GetDirectoryName(StartupOptions.ExportAddressPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await File.WriteAllTextAsync(StartupOptions.ExportAddressPath, network.ListenAddress).ConfigureAwait(true);
        }

        // Настройки звонков: адреса STUN/TURN из настроек применяются к следующему звонку (ST-01).
        await Call.InitializeCallSettingsAsync().ConfigureAwait(true);

        // Готовность к звонкам: подписка на входящий топик (CA-06).
        await _calls.StartAsync().ConfigureAwait(true);

        // Фоновый режим: трей поднимается, только если его включил пользователь (CA-06, §4.3).
        await Background.InitializeAsync().ConfigureAwait(true);

        await Feed.RefreshAsync().ConfigureAwait(true);
        await RefreshChannelListAsync().ConfigureAwait(true);

        // Открытие экрана по параметру запуска: --screen=channels (демонстрация и приёмка).
        if (string.Equals(StartupOptions.Screen, "channels", StringComparison.OrdinalIgnoreCase))
        {
            await OpenChannelsAsync().ConfigureAwait(true);
        }
        else if (string.Equals(StartupOptions.Screen, "team", StringComparison.OrdinalIgnoreCase))
        {
            await OpenTeamAsync().ConfigureAwait(true);
        }
        else if (string.Equals(StartupOptions.Screen, "teaminvite", StringComparison.OrdinalIgnoreCase))
        {
            // Демонстрация приглашения сразу в QR (AU-03, AU-06).
            await OpenTeamAsync().ConfigureAwait(true);
            await Team.CreateInviteCommand.ExecuteAsync(null).ConfigureAwait(true);
        }
        else if (string.Equals(StartupOptions.Screen, "identity", StringComparison.OrdinalIgnoreCase))
        {
            await OpenIdentityAsync().ConfigureAwait(true);
        }
        else if (string.Equals(StartupOptions.Screen, "storage", StringComparison.OrdinalIgnoreCase))
        {
            await OpenStorageAsync().ConfigureAwait(true);
        }
        else if (string.Equals(StartupOptions.Screen, "blocked", StringComparison.OrdinalIgnoreCase))
        {
            await OpenBlockedAsync().ConfigureAwait(true);
        }
        else if (string.Equals(StartupOptions.Screen, "background", StringComparison.OrdinalIgnoreCase))
        {
            await OpenBackgroundAsync().ConfigureAwait(true);
        }
        else if (string.Equals(StartupOptions.Screen, "channel", StringComparison.OrdinalIgnoreCase))
        {
            await OpenChannelAsync(Feed.MyChannelId).ConfigureAwait(true);
        }
        else if (string.Equals(StartupOptions.Screen, "cover", StringComparison.OrdinalIgnoreCase))
        {
            await OpenCoverDemoAsync().ConfigureAwait(true);
        }
        else if (string.Equals(StartupOptions.Screen, "comments", StringComparison.OrdinalIgnoreCase))
        {
            await OpenCommentsDemoAsync().ConfigureAwait(true);
        }
        else if (string.Equals(StartupOptions.Screen, "video", StringComparison.OrdinalIgnoreCase))
        {
            await OpenVideoDemoAsync().ConfigureAwait(true);
        }
        else if (string.Equals(StartupOptions.Screen, "chat", StringComparison.OrdinalIgnoreCase))
        {
            await OpenChatDemoAsync().ConfigureAwait(true);
        }
        else if (string.Equals(StartupOptions.Screen, "player", StringComparison.OrdinalIgnoreCase))
        {
            await DemoPlayer.InitializeAsync().ConfigureAwait(true);
            CurrentView = DemoPlayer;

            // Демонстрация сразу показывает кадр: воспроизведение включается само.
            DemoPlayer.TogglePlayPauseCommand.Execute(null);
            StatusText = "Встроенный WebM-плеер: свой разбор контейнера и свой декодер (PL-01).";
        }
        else if (string.Equals(StartupOptions.Screen, "compose", StringComparison.OrdinalIgnoreCase))
        {
            await OpenComposeAsync().ConfigureAwait(true);

            // Пример текста с опечаткой: подчёркивание и подсказки видно сразу (AC-12).
            Compose.Text = "Во дворе на Садовой провалился асфальт. Машыны объезжают по дороге.";

            // Показываем панель подсказок для первого опечатанного слова.
            await Task.Delay(1200).ConfigureAwait(true);
            Compose.Spell.SelectedIssue = Compose.Spell.Issues.FirstOrDefault();
        }
        else if (string.Equals(StartupOptions.Screen, "media", StringComparison.OrdinalIgnoreCase))
        {
            await OpenComposeAsync().ConfigureAwait(true);
            OpenMediaEditorSample();
        }
        else if (string.Equals(StartupOptions.Screen, "mediapoc", StringComparison.OrdinalIgnoreCase))
        {
            OpenMediaPipelineCommand.Execute(null);

            // Демонстрация: конвейер прогоняется сразу, чтобы этапы были видны на экране.
            MediaPipeline.RunCommand.Execute(null);
        }
        else if (string.Equals(StartupOptions.Screen, "call", StringComparison.OrdinalIgnoreCase))
        {
            OpenCallCommand.Execute(null);
            await Call.RefreshAsync().ConfigureAwait(true);

            // Демонстрация звонка между двумя экземплярами: вызов или автоприём.
            if (StartupOptions.AutoCall is not null)
            {
                Call.AutoPeerAddress = StartupOptions.PeerAddress;
                Call.AutoAccept = string.Equals(StartupOptions.AutoCall, "accept", StringComparison.OrdinalIgnoreCase);

                if (string.Equals(StartupOptions.AutoCall, "call", StringComparison.OrdinalIgnoreCase))
                {
                    await Call.StartAutoCallAsync().ConfigureAwait(true);
                }
            }
        }

        var identity = result.Created
            ? $"Создан «{result.Manifest.Name}». Ключ: {result.Identity.ShortFingerprint}"
            : $"Ключ: {result.Identity.ShortFingerprint} · канал {result.Identity.ChannelId}";

        StatusText = network.Available
            ? $"{identity} · сеть: {network.ListenAddress}"
            : $"{identity} · нет связи с сетью";

        // Каталог данных ОС может быть закрыт для записи: тогда приложение работает
        // с запасным каталогом, и об этом сказано прямо в строке состояния (§5.6).
        if (!string.IsNullOrWhiteSpace(StartupOptions.DataRootNotice))
        {
            StatusText += " · " + StartupOptions.DataRootNotice;
        }
    }

    /// <summary>Раскладка по ширине окна (§9.6): до 600 — компактная, до 1024 — планшет, дальше — ПК.</summary>
    public void ApplyLayout(double width)
    {
        ShowBottomNavigation = width < 600;
        ShowNavigation = width >= 600;
        ShowChannelList = width >= 1024;
    }

    [RelayCommand]
    private void NewPost()
    {
        CurrentView = Compose;
        StatusText = "Публикация сохранится локально и уйдёт в сеть при синхронизации.";
    }

    [RelayCommand]
    public void BackToFeed()
    {
        CurrentView = Feed;
        StatusText = "Готово";
    }

    /// <summary>Переход к экрану комментариев (FE-03).</summary>
    public void ShowComments() => CurrentView = Comments;

    /// <summary>Экран «Каналы» (CH-06, экран 04).</summary>
    [RelayCommand]
    private async Task OpenChannelsAsync()
    {
        await Channels.RefreshAsync().ConfigureAwait(true);
        CurrentView = Channels;
        StatusText = "Подключение по инвайту: вставьте ссылку roy://join/…";
    }

    /// <summary>Экран «Команда» (AU-06, экран 08).</summary>
    [RelayCommand]
    private async Task OpenTeamAsync()
    {
        await Team.RefreshAsync().ConfigureAwait(true);
        CurrentView = Team;
        StatusText = "Участники канала, их роли и права.";
    }

    /// <summary>Экран «Новая новость» (CO-01).</summary>
    [RelayCommand]
    private Task OpenComposeAsync()
    {
        CurrentView = Compose;
        StatusText = "Редактор новости: текст, вложения и медиаредактор.";
        return Task.CompletedTask;
    }

    /// <summary>Демонстрационный макет медиаредактора: вложения и правка видео (§9.7).</summary>
    private void OpenMediaEditorSample()
    {
        Compose.AddPhotoCommand.Execute(null);
        Compose.AddVideoCommand.Execute(null);

        var video = Compose.Attachments.FirstOrDefault(a => a.IsVideo);
        if (video is not null)
        {
            Compose.EditAttachmentCommand.Execute(video);
        }

        StatusText = "Медиаредактор: кадрирование, поворот, масштаб и обрезка видео (§9.7).";
    }

    /// <summary>Экран проверки медиа-конвейера (PoC этапа 0, §5.8).</summary>
    [RelayCommand]
    private void OpenMediaPipeline()
    {
        CurrentView = MediaPipeline;
        StatusText = "Медиа-конвейер: конвертация, валидация и описание раздачи.";
    }

    /// <summary>Экран проверки WebRTC-стека и захвата экрана (PoC этапа 0, §5.10).</summary>
    [RelayCommand]
    private void OpenCall()
    {
        CurrentView = Call;
        StatusText = "Звонок 1:1: выбор собеседника, входящие вызовы, видео и звук.";
    }

    /// <summary>Карточка канала: описание, авторы, новости и лист блокировки (экран 06, 09).</summary>
    [RelayCommand]
    private async Task OpenChannelAsync(string channelId)
    {
        await Channel.OpenAsync(channelId).ConfigureAwait(true);
        CurrentView = Channel;
        StatusText = "Канал: описание, авторы и последние новости.";
    }

    /// <summary>
    /// Демонстрация обложки канала (--screen=cover): владелец публикует обложку,
    /// файл раздаётся по P2P, экран «Канал» показывает её (§5.11).
    /// </summary>
    private async Task OpenCoverDemoAsync()
    {
        if (_demoCoverImage is not null)
        {
            var published = await Channel.PublishDemoCoverAsync(_demoCoverImage()).ConfigureAwait(true);
            StatusText = published
                ? "Обложка канала опубликована: файл передаётся только по P2P (§5.11)."
                : "Обложку опубликовать не удалось.";
        }

        await OpenChannelAsync(Feed.MyChannelId).ConfigureAwait(true);
    }

    /// <summary>
    /// Демонстрация закрытых комментариев (--screen=comments, CM-03): автор публикует
    /// новость с запретом комментариев, экран показывает, что поле ввода скрыто.
    /// </summary>
    private async Task OpenCommentsDemoAsync()
    {
        Compose.AllowComments = false;
        Compose.Text = "Новость с закрытыми комментариями: автор запретил их в редакторе.";
        await Compose.PublishCommand.ExecuteAsync(null).ConfigureAwait(true);

        await Feed.RefreshAsync().ConfigureAwait(true);

        var item = Feed.Items.FirstOrDefault();
        if (item is null)
        {
            StatusText = "Лента пуста: экран комментариев показывать не к чему.";
            return;
        }

        await Comments.OpenAsync(item.ChannelId, item.EventId, item.Text, item.AllowComments).ConfigureAwait(true);
        ShowComments();
        StatusText = "Комментарии закрыты автором: поле ввода скрыто (CM-03).";
    }

    /// <summary>
    /// Демонстрация публикации видео (--screen=video): ролик конвертируется
    /// в WebM (VP9 и Opus) и публикуется в ленту, файл раздаётся только по P2P.
    /// </summary>
    private async Task OpenVideoDemoAsync()
    {
        if (_demoVideo is not null)
        {
            var duration = 2d;

            Compose.Attachments.Add(new AttachmentItem
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = "demo-video.webm",
                Content = _demoVideo(),
                IsVideo = true,
                TrimEnd = duration,
                Duration = duration,
            });

            Compose.Text = "Ролик в ленте: WebM, VP9 и Opus, файл передаётся только по P2P (§5.7).";
            await Compose.PublishCommand.ExecuteAsync(null).ConfigureAwait(true);
        }

        await Feed.RefreshAsync().ConfigureAwait(true);

        // Ролик сразу играет: кадр декодирует встроенный плеер (PL-01).
        foreach (var item in Feed.Items)
        {
            if (item.Player is { } player)
            {
                player.TogglePlayPauseCommand.Execute(null);
                break;
            }
        }

        StatusText = "Видео опубликовано: конвертация в WebM, раздача только по P2P (MD-02).";
    }

    /// <summary>
    /// Демонстрация личного диалога (--screen=chat): берётся первый собеседник
    /// из подписанных каналов. Если собеседников нет, открывается пустой диалог.
    /// </summary>
    private async Task OpenChatDemoAsync()
    {
        foreach (var channel in ChannelList)
        {
            await Channel.OpenAsync(channel.ChannelId).ConfigureAwait(true);

            var author = Channel.Authors.FirstOrDefault(a =>
                !string.Equals(a.Ed25519PublicKey, _ownFingerprint, StringComparison.Ordinal));

            if (author is not null)
            {
                await OpenChatAsync(author).ConfigureAwait(true);
                return;
            }
        }

        CurrentView = Chat;
        StatusText = "Личные сообщения: откройте канал и нажмите «Написать» у автора.";
    }

    /// <summary>
    /// Личный диалог с автором канала (DM-01, экран 07): конверт шифруется для
    /// получателя, отправитель известен по манифесту канала.
    /// </summary>
    public async Task OpenChatAsync(ChannelAuthorItem author)
    {
        await Chat
            .OpenAsync(
                author.Ed25519PublicKey,
                author.X25519PublicKey,
                author.ChannelId,
                author.DisplayName,
                author.ChannelName)
            .ConfigureAwait(true);

        CurrentView = Chat;
        StatusText = "Личное сообщение: содержимое зашифровано, транспорт видит только метаданные.";
    }

    /// <summary>Экран «Заблокированные» (экран 10).</summary>
    [RelayCommand]
    private async Task OpenBlockedAsync()
    {
        await Blocked.RefreshAsync().ConfigureAwait(true);
        CurrentView = Blocked;
        StatusText = "Заблокированные каналы и авторы: скрыто только на этом устройстве.";
    }

    /// <summary>Экран «Хранилище»: лимит кэша, занятое место и переключатели передач (ST-01, MD-04).</summary>
        /// <summary>Экран «Приватность»: что приложение не делает и что видно сети (ST-01, §10.4).</summary>
    [RelayCommand]
    private void OpenPrivacy()
    {
        Privacy.Refresh();
        CurrentView = Privacy;
        StatusText = "Приватность: внешние сервисы, видимые сети данные и локальные данные.";
    }

[RelayCommand]
    private async Task OpenStorageAsync()
    {
        await Storage.RefreshAsync().ConfigureAwait(true);
        CurrentView = Storage;
        StatusText = "Хранилище: лимит кэша, занятое место и файлы на устройстве.";
    }

    /// <summary>Экран «Фон»: трей, автозапуск и ограничения фонового режима (ST-01, CA-06).</summary>
    [RelayCommand]
    private async Task OpenBackgroundAsync()
    {
        await Background.RefreshAsync().ConfigureAwait(true);
        CurrentView = Background;
        StatusText = "Фон: трей, автозапуск и то, что возможно на этой платформе.";
    }

    /// <summary>Экран «Личность»: полный ключ в QR, резервная копия и импорт (ID-02, ID-05).</summary>
    [RelayCommand]
    private async Task OpenIdentityAsync()
    {
        await Identity.RefreshAsync().ConfigureAwait(true);
        CurrentView = Identity;
        StatusText = "Полный ключ в QR и перенос личности в двух частях.";
    }

    /// <summary>Выбор канала в колонке списка широкой раскладки.</summary>
    [RelayCommand]
    private async Task SelectChannelAsync(ChannelNavItem item)
    {
        SelectedChannel = item;
        Feed.ChannelFilter = item.ChannelId;
        await Feed.RefreshAsync().ConfigureAwait(true);
    }

    /// <summary>Синхронизация с пирами (CH-03): приём, отдача, сводки и запросы (§8.2).</summary>
    [RelayCommand]
    private async Task SyncAsync()
    {
        var report = await _sync.RunAsync().ConfigureAwait(true);
        await _sync.PublishLocalAsync().ConfigureAwait(true);
        await _sync.PublishSummariesAsync().ConfigureAwait(true);

        // Раздача медиа: запрошенные куски отдаются пирам, полученные — принимаются (§5.7).
        if (_media is not null)
        {
            await _media.PumpAsync().ConfigureAwait(true);
        }
        await Feed.RefreshAsync().ConfigureAwait(true);
        await RefreshChannelListAsync().ConfigureAwait(true);

        // Очередь личных сообщений: всё, что осталось без сети, уходит повторно (DM-04).
        var flushed = await _direct.FlushAsync().ConfigureAwait(true);

        StatusText = report.Unavailable
            ? "Нет связи с сетью: события сохраняются локально."
            : $"Синхронизация: принято {report.Accepted}, скрыто {report.AcceptedNotDisplayed}, "
              + $"конфликтов {report.Conflicts}, отклонено {report.Rejected}";

        if (flushed > 0)
        {
            StatusText += $"; личных сообщений отправлено {flushed}";
        }
    }

    private async Task RefreshChannelListAsync()
    {
        ChannelList.Clear();

        foreach (var channel in await _channels.ListAsync().ConfigureAwait(true))
        {
            ChannelList.Add(channel);
        }
    }
}

/// <summary>Источник списка каналов для навигации (широкая раскладка).</summary>
public interface IChannelListSource
{
    Task<IReadOnlyList<ChannelNavItem>> ListAsync();
}

/// <summary>Канал в навигации: идентификатор и название.</summary>
public sealed class ChannelNavItem
{
    public ChannelNavItem(string channelId, string name)
    {
        ChannelId = channelId;
        Name = name;
    }

    public string ChannelId { get; }

    public string Name { get; }
}
