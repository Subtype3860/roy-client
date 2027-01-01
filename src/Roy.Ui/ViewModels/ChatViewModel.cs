using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Identity;
using Roy.Core.Messages;
using Roy.Core.Protocol;

namespace Roy.Ui.ViewModels;

/// <summary>Сообщение в диалоге: текст, время и статус доставки.</summary>
public sealed class ChatMessageItem
{
    public ChatMessageItem(string text, string timeLabel, string statusLabel, bool outgoing, string accentColor)
    {
        Text = text;
        TimeLabel = timeLabel;
        StatusLabel = statusLabel;
        Outgoing = outgoing;
        AccentColor = accentColor;
    }

    public string Text { get; }

    public string TimeLabel { get; }

    public string StatusLabel { get; }

    public bool Outgoing { get; }

    public string AccentColor { get; }
}

/// <summary>
/// Экран «Личное сообщение» (экран 07, §5.9, DM-01…DM-07): переписка с автором канала,
/// статусы доставки и отметка о сквозном шифровании.
/// </summary>
public sealed partial class ChatViewModel : ViewModelBase
{
    private readonly DirectMessaging _messaging;
    private readonly INetworkSyncTransport _network;
    private readonly DirectMessageHub _hub;
    private readonly IIdentityVault _vault;
    private readonly Action? _onClose;

    /// <summary>Обновление истории не пересекается: список меняется только целиком.</summary>
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    [ObservableProperty]
    private string _peerKey = string.Empty;

    [ObservableProperty]
    private string _peerX25519Key = string.Empty;

    [ObservableProperty]
    private string _channelId = string.Empty;

    [ObservableProperty]
    private string _peerName = string.Empty;

    [ObservableProperty]
    private string _channelName = string.Empty;

    [ObservableProperty]
    private string _input = string.Empty;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private string? _errorMessage;

    /// <summary>Цвет идентикона собеседника.</summary>
    [ObservableProperty]
    private string _accentColor = "#FF4500";

    public ChatViewModel(
        DirectMessaging messaging,
        INetworkSyncTransport network,
        DirectMessageHub hub,
        IIdentityVault vault,
        Action? onClose = null)
    {
        _messaging = messaging;
        _network = network;
        _hub = hub;
        _vault = vault;
        _onClose = onClose;

        _hub.MessageReceived += OnMessageReceived;
        _hub.StatusChanged += OnStatusChanged;
    }

    /// <summary>История переписки.</summary>
    public ObservableCollection<ChatMessageItem> Messages { get; } = [];

    /// <summary>Выбран ли собеседник: пустой диалог только для показа.</summary>
    public bool HasPeer => !string.IsNullOrEmpty(PeerKey);

    /// <summary>Заголовок диалога: имя автора либо подсказка, что собеседник не выбран.</summary>
    public string PeerTitle => HasPeer ? PeerName : "Диалог не выбран";

    /// <summary>Подпись под именем: канал автора либо подсказка, где взять собеседника.</summary>
    public string PeerSubtitle => HasPeer
        ? ChannelName
        : "Откройте канал и нажмите «Написать» у автора.";

    /// <summary>Открывает диалог с автором канала (DM-01).</summary>
    public async Task OpenAsync(
        string peerEd25519Key,
        string peerX25519Key,
        string channelId,
        string peerName,
        string channelName)
    {
        PeerKey = peerEd25519Key;
        PeerX25519Key = peerX25519Key;
        ChannelId = channelId;
        PeerName = peerName;
        ChannelName = channelName;
        AccentColor = AccentFor(peerEd25519Key);

        // Топик диалога известен обеим сторонам: конверты приходят без адресации пиру (§5.9).
        var identity = await _vault.GetOrCreateAsync().ConfigureAwait(true);
        OwnFingerprint = identity.Fingerprint;
        _network.SubscribeTopic(DirectMessageTopic.For(identity.Fingerprint, peerEd25519Key));

        await RefreshAsync().ConfigureAwait(true);
    }

    /// <summary>История переписки с собеседником (DM-03).</summary>
    [RelayCommand]
    public async Task RefreshAsync()
    {
        await _refreshGate.WaitAsync().ConfigureAwait(true);

        try
        {
            Messages.Clear();

            foreach (var record in await _messaging.HistoryAsync(PeerKey).ConfigureAwait(true))
            {
                Messages.Add(new ChatMessageItem(
                    record.Text,
                    record.CreatedAt.ToLocalTime().ToString("HH:mm"),
                    StatusLabel(record),
                    record.Outgoing,
                    AccentFor(record.PeerEd25519Key)));
            }
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    /// <summary>Отправка сообщения (DM-02, DM-03).</summary>
    [RelayCommand]
    private async Task SendAsync()
    {
        ErrorMessage = null;
        StatusMessage = string.Empty;

        var text = Input.Trim();
        if (text.Length == 0)
        {
            return;
        }

        try
        {
            var record = await _messaging
                .SendAsync(PeerKey, PeerX25519Key, ChannelId, text)
                .ConfigureAwait(true);

            Input = string.Empty;
            StatusMessage = record.Status == DirectMessageStatus.Sent
                ? "Отправлено. Сообщение зашифровано для получателя."
                : "Получатель сейчас не в сети: сообщение ждёт в очереди и уйдёт позже.";

            await RefreshAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private void Close() => _onClose?.Invoke();

    /// <summary>Собственный отпечаток: нужен для вычисления топика диалога.</summary>
    public string OwnFingerprint { get; private set; } = string.Empty;

    private void OnMessageReceived(object? sender, DirectMessageRecord record)
    {
        if (!string.Equals(record.PeerEd25519Key, PeerKey, StringComparison.Ordinal))
        {
            return;
        }

        StatusMessage = "Пришло новое сообщение.";
        _ = RefreshAsync();
    }

    private void OnStatusChanged(object? sender, string id)
        => _ = RefreshAsync();

    private static string StatusLabel(DirectMessageRecord record)
        => record.Status switch
        {
            DirectMessageStatus.Waiting => "ждёт получателя",
            DirectMessageStatus.Sent => "отправлено",
            DirectMessageStatus.Delivered => "доставлено",
            _ => "ошибка",
        };

    private static string AccentFor(string seed)
    {
        try
        {
            var body = seed.StartsWith(KeyFingerprint.Prefix, StringComparison.Ordinal)
                ? seed[KeyFingerprint.Prefix.Length..]
                : seed;

            return Identicon.FromPublicKey(Hashing.Base32Decode(body)).ForegroundHex;
        }
        catch (FormatException)
        {
            return "#FF4500";
        }
    }
}
