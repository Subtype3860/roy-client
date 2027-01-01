using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Channels;

namespace Roy.Ui.ViewModels;

/// <summary>
/// Экран «Заблокированные» (экран 10, §9.2): что скрыто на этом устройстве,
/// сколько освобождено места и как вернуть канал в ленту.
/// </summary>
public sealed partial class BlockedViewModel : ViewModelBase
{
    private readonly ILocalStore _store;
    private readonly BlockChannel _blocks;
    private readonly MediaPolicyEngine _policy;
    private readonly Action? _onClose;

    public BlockedViewModel(
        ILocalStore store,
        BlockChannel blocks,
        MediaPolicyEngine policy,
        Action? onClose = null)
    {
        _store = store;
        _blocks = blocks;
        _policy = policy;
        _onClose = onClose;
    }

    /// <summary>Заблокированные каналы и авторы.</summary>
    public ObservableCollection<BlockedChannelItem> Blocked { get; } = [];

    /// <summary>Сколько каналов заблокировано.</summary>
    [ObservableProperty]
    private int _blockedChannelsCount;

    /// <summary>Сколько авторов заблокировано.</summary>
    [ObservableProperty]
    private int _blockedAuthorsCount;

    /// <summary>Освобождённое место после удаления файлов заблокированных каналов.</summary>
    [ObservableProperty]
    private string _freedText = string.Empty;

    [ObservableProperty]
    private string? _statusMessage;

    [ObservableProperty]
    private string? _errorMessage;

    /// <summary>Обновляет список блокировок и объём освобождённого места (CH-08).</summary>
    [RelayCommand]
    public async Task RefreshAsync()
    {
        Blocked.Clear();

        var blocks = await _store.LoadBlocksAsync().ConfigureAwait(true);
        foreach (var block in blocks)
        {
            var name = block.Target;
            if (string.Equals(block.Kind, BlockKinds.Channel, StringComparison.Ordinal))
            {
                var manifest = await _store.LoadManifestAsync(block.Target).ConfigureAwait(true);
                name = manifest?.Name ?? block.Target;
            }
            else if (string.Equals(block.Kind, BlockKinds.Author, StringComparison.Ordinal))
            {
                name = block.Target.Length <= 18 ? block.Target : block.Target[..18] + "…";
            }

            Blocked.Add(new BlockedChannelItem(block.Kind, block.Target, name, block.BlockedAt));
        }

        BlockedChannelsCount = Blocked.Count(item => item.Kind == BlockKinds.Channel);
        BlockedAuthorsCount = Blocked.Count(item => item.Kind == BlockKinds.Author);

        long freed = 0;
        foreach (var item in Blocked)
        {
            if (item.Kind == BlockKinds.Channel)
            {
                freed += _policy.GetChannelBytes(item.Target);
            }
        }

        FreedText = StorageViewModel.Format(freed);
    }

    /// <summary>Снять блокировку: канал вернётся в ленту, файлы сами не восстановятся (AC-11).</summary>
    [RelayCommand]
    private async Task UnblockAsync(BlockedChannelItem item)
    {
        ErrorMessage = null;
        await _blocks.RemoveAsync(item.Kind, item.Target).ConfigureAwait(true);
        StatusMessage = $"«{item.Name}» разблокирован. Скачанные файлы заново не восстанавливаются.";
        await RefreshAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private void Close() => _onClose?.Invoke();
}

/// <summary>Заблокированная цель на экране «Заблокированные».</summary>
public sealed class BlockedChannelItem
{
    public BlockedChannelItem(string kind, string target, string name, DateTimeOffset blockedAt)
    {
        Kind = kind;
        Target = target;
        Name = name;
        BlockedAt = blockedAt;
    }

    public string Kind { get; }

    public string Target { get; }

    public string Name { get; }

    public DateTimeOffset BlockedAt { get; }

    public string KindLabel => Kind == BlockKinds.Channel ? "Канал" : Kind == BlockKinds.Author ? "Автор" : "Пир";

    public string TimeLabel => BlockedAt.ToLocalTime().ToString("d MMM yyyy");
}
