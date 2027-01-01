using System.Text.Json.Nodes;
using Roy.Application.Abstractions;
using Roy.Core.Protocol;

namespace Roy.Infrastructure.Sync;

/// <summary>
/// Локальный транспорт синхронизации этапа 1: события пиров хранятся в общем каталоге
/// как отдельные файлы. Каждый узел читает чужие события, проверяет их и публикует свои.
/// Реализация заменяется на libp2p за этим же портом (§5.5) — код приложения не меняется.
/// </summary>
public sealed class FileSyncTransport : ISyncTransport
{
    private readonly string _inboxDirectory;
    private readonly string _outboxDirectory;
    private readonly HashSet<string> _published = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);

    public FileSyncTransport(string rootDirectory)
    {
        _inboxDirectory = Path.Combine(rootDirectory, "inbox");
        _outboxDirectory = Path.Combine(rootDirectory, "outbox");

        Directory.CreateDirectory(_inboxDirectory);
        Directory.CreateDirectory(_outboxDirectory);
    }

    public bool IsAvailable => Directory.Exists(_inboxDirectory) && Directory.Exists(_outboxDirectory);

    public string Description => "Локальный файловый обменник событий (замена libp2p в этапе 1).";

    public async Task PublishAsync(SignedEvent evt, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var fileName = SafeFileName(evt.Id) + ".json";
            var path = Path.Combine(_outboxDirectory, fileName);
            if (File.Exists(path))
            {
                return;
            }

            var json = evt.ToJson();
            var temp = path + ".tmp";
            await File.WriteAllTextAsync(temp, CanonicalJson.SerializeToString(json), cancellationToken)
                .ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
            _published.Add(evt.Id);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<SignedEvent>> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        var result = new List<SignedEvent>();

        foreach (var file in Directory.EnumerateFiles(_outboxDirectory, "*.json"))
        {
            cancellationToken.ThrowIfCancellationRequested();

            string text;
            try
            {
                text = await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException)
            {
                continue;
            }

            // Файл из сети: битый JSON и повторяющиеся ключи — отказ, а не падение (AC-13).
            var node = JsonRead.ParseObject(text);
            if (node is null)
            {
                continue;
            }

            if (node is not JsonObject obj)
            {
                continue;
            }

            if (!SignedEvent.TryFromWire(obj, out var evt, out _) || evt is null)
            {
                continue;
            }

            result.Add(evt);
        }

        return result;
    }

    /// <summary>Имя файла без небезопасных символов: id события — «sha256:&lt;hex&gt;» (§5.5).</summary>
    private static string SafeFileName(string id)
        => string.Concat(id.Select(c => char.IsLetterOrDigit(c) ? c : '_'));
}
