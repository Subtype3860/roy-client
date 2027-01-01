using System.Text.Json;
using System.Text.Json.Nodes;
using Roy.Application.Abstractions;
using Roy.Core.Media;

namespace Roy.Infrastructure.Storage;

/// <summary>
/// Медиакэш устройства (§5.6): куски раздачи и собранные проверенные файлы
/// в приватном каталоге данных приложения. Дополнительно ведётся учёт объёма,
/// последнего обращения и отданных байтов — это основа квоты и экрана
/// «Хранилище» (MD-04, MD-05, MD-11).
/// </summary>
public sealed class FileMediaCache : IMediaCache
{
    private readonly string _root;
    private readonly string _indexPath;
    private readonly IClock _clock;
    private readonly Dictionary<string, MediaCacheEntry> _entries = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public FileMediaCache(string root, IClock? clock = null)
    {
        _root = Path.Combine(root, "media");
        Directory.CreateDirectory(_root);
        _indexPath = Path.Combine(_root, "index.json");
        _clock = clock ?? new FixedClock();
        LoadIndex();
    }

    public long UsedBytes
    {
        get
        {
            lock (_gate)
            {
                return _entries.Values.Sum(entry => entry.SizeBytes);
            }
        }
    }

    public void SavePiece(string mediaId, int index, byte[] data)
    {
        lock (_gate)
        {
            var directory = PieceDirectory(mediaId);
            Directory.CreateDirectory(directory);
            WriteAtomic(Path.Combine(directory, index.ToString("D6") + ".bin"), data);
            RefreshEntry(mediaId);
        }
    }

    public byte[]? LoadPiece(string mediaId, int index)
    {
        lock (_gate)
        {
            var path = Path.Combine(PieceDirectory(mediaId), index.ToString("D6") + ".bin");
            if (!File.Exists(path))
            {
                return null;
            }

            Touch(mediaId);
            return File.ReadAllBytes(path);
        }
    }

    /// <summary>
    /// Удаляет кусок раздачи: битый кусок не должен собираться в файл (AC-14).
    /// После удаления кусок запрашивается у пиров заново.
    /// </summary>
    public void RemovePiece(string mediaId, int index)
    {
        lock (_gate)
        {
            var path = Path.Combine(PieceDirectory(mediaId), index.ToString("D6") + ".bin");
            if (!File.Exists(path))
            {
                return;
            }

            File.Delete(path);
            RefreshEntry(mediaId);
        }
    }

    public void SaveFile(string mediaId, byte[] content)
    {
        lock (_gate)
        {
            var directory = Path.Combine(_root, Sanitize(mediaId));
            Directory.CreateDirectory(directory);
            WriteAtomic(Path.Combine(directory, "file.bin"), content);
            RefreshEntry(mediaId);
        }
    }

    public byte[]? LoadFile(string mediaId)
    {
        lock (_gate)
        {
            var path = Path.Combine(_root, Sanitize(mediaId), "file.bin");
            if (!File.Exists(path))
            {
                return null;
            }

            Touch(mediaId);
            return File.ReadAllBytes(path);
        }
    }

    /// <summary>Путь к собранному файлу; null — файла ещё нет (PL-01).</summary>
    public string? FilePath(string mediaId)
    {
        lock (_gate)
        {
            var path = Path.Combine(_root, Sanitize(mediaId), "file.bin");
            return File.Exists(path) ? path : null;
        }
    }

    public void Track(string mediaId, MediaKind kind, long totalBytes, long receivedBytes, string channelId = "")
    {
        lock (_gate)
        {
            var current = _entries.GetValueOrDefault(mediaId);
            _entries[mediaId] = new MediaCacheEntry(
                mediaId,
                kind,
                current?.SizeBytes ?? 0,
                receivedBytes,
                totalBytes,
                current?.BytesUploaded ?? 0,
                current?.LastAccessUtc ?? _clock.UtcNow,
                current?.Active ?? false)
            {
                ChannelId = string.IsNullOrEmpty(channelId) ? current?.ChannelId ?? string.Empty : channelId,
            };

            RefreshEntry(mediaId);
        }
    }

    public void SetActive(string mediaId, bool active)
    {
        lock (_gate)
        {
            var current = _entries.GetValueOrDefault(mediaId);
            if (current is null)
            {
                current = new MediaCacheEntry(mediaId, MediaKind.Photo, 0, 0, 0, 0, _clock.UtcNow, false);
            }

            _entries[mediaId] = current with { Active = active };
            SaveIndex();
        }
    }

    public void Touch(string mediaId)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(mediaId, out var current))
            {
                _entries[mediaId] = current with { LastAccessUtc = _clock.UtcNow };
                SaveIndex();
            }
        }
    }

    public void AddUploaded(string mediaId, long bytes)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(mediaId, out var current))
            {
                _entries[mediaId] = current with { BytesUploaded = current.BytesUploaded + bytes };
                SaveIndex();
            }
        }
    }

    public void AddReceived(string mediaId, long bytes)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(mediaId, out var current))
            {
                _entries[mediaId] = current with { BytesReceived = current.BytesReceived + bytes };
                SaveIndex();
            }
        }
    }

    public IReadOnlyList<MediaCacheEntry> ListEntries()
    {
        lock (_gate)
        {
            return _entries.Values.OrderBy(entry => entry.LastAccessUtc).ToList();
        }
    }

    public bool Remove(string mediaId)
    {
        lock (_gate)
        {
            var directory = Path.Combine(_root, Sanitize(mediaId));
            var existed = Directory.Exists(directory);
            if (existed)
            {
                Directory.Delete(directory, recursive: true);
            }

            var removed = _entries.Remove(mediaId);
            if (existed || removed)
            {
                SaveIndex();
            }

            return existed || removed;
        }
    }

    public long RemoveChannel(string channelId)
    {
        lock (_gate)
        {
            var victims = _entries.Values
                .Where(entry => string.Equals(entry.ChannelId, channelId, StringComparison.Ordinal))
                .ToList();

            long freed = 0;
            foreach (var victim in victims)
            {
                var directory = Path.Combine(_root, Sanitize(victim.MediaId));
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }

                freed += victim.SizeBytes;
                _entries.Remove(victim.MediaId);
            }

            if (victims.Count > 0)
            {
                SaveIndex();
            }

            return freed;
        }
    }

    /// <summary>Пересчитывает объём записи по диску и сохраняет индекс.</summary>
    private void RefreshEntry(string mediaId)
    {
        var current = _entries.GetValueOrDefault(mediaId);
        var size = MeasureDirectory(Path.Combine(_root, Sanitize(mediaId)));
        var kind = current?.Kind ?? MediaKind.Photo;

        _entries[mediaId] = new MediaCacheEntry(
            mediaId,
            kind,
            size,
            current?.BytesReceived ?? 0,
            current?.BytesTotal ?? 0,
            current?.BytesUploaded ?? 0,
            _clock.UtcNow,
            current?.Active ?? false)
        {
            ChannelId = current?.ChannelId ?? string.Empty,
        };

        SaveIndex();
    }

    private void LoadIndex()
    {
        if (!File.Exists(_indexPath))
        {
            return;
        }

        var staleActive = false;

        try
        {
            var root = JsonNode.Parse(File.ReadAllText(_indexPath)) as JsonObject;
            var entries = root?["entries"] as JsonObject;
            if (entries is null)
            {
                return;
            }

            foreach (var pair in entries)
            {
                if (pair.Value is not JsonObject value)
                {
                    continue;
                }

                var mediaId = value["mediaId"]?.GetValue<string>() ?? pair.Key;
                var kind = value["kind"]?.GetValue<string>() == "video" ? MediaKind.Video : MediaKind.Photo;
                var size = value["sizeBytes"]?.GetValue<long>() ?? 0;
                var received = value["bytesReceived"]?.GetValue<long>() ?? 0;
                var total = value["bytesTotal"]?.GetValue<long>() ?? 0;
                var uploaded = value["bytesUploaded"]?.GetValue<long>() ?? 0;
                var lastAccess = value["lastAccessUtc"]?.GetValue<DateTimeOffset>() ?? _clock.UtcNow;
                var active = value["active"]?.GetValue<bool>() ?? false;
                var channelId = value["channelId"]?.GetValue<string>() ?? string.Empty;

                // Активная загрузка не переживает перезапуск: после убийства процесса
                // флаг снимается, иначе запись навсегда осталась бы невытесняемой (AC-14).
                staleActive |= active;

                _entries[mediaId] = new MediaCacheEntry(
                    mediaId, kind, size, received, total, uploaded, lastAccess, Active: false)
                {
                    ChannelId = channelId,
                };
            }
        }
        catch (JsonException)
        {
            // Повреждённый индекс не должен ломать запуск: учёт начнётся заново.
            _entries.Clear();
        }

        if (staleActive)
        {
            SaveIndex();
        }
    }

    private void SaveIndex()
    {
        var entries = new JsonObject();
        foreach (var entry in _entries.Values)
        {
            entries[entry.MediaId] = new JsonObject
            {
                ["mediaId"] = entry.MediaId,
                ["kind"] = entry.Kind == MediaKind.Video ? "video" : "photo",
                ["sizeBytes"] = entry.SizeBytes,
                ["bytesReceived"] = entry.BytesReceived,
                ["bytesTotal"] = entry.BytesTotal,
                ["bytesUploaded"] = entry.BytesUploaded,
                ["lastAccessUtc"] = entry.LastAccessUtc,
                ["active"] = entry.Active,
                ["channelId"] = entry.ChannelId,
            };
        }

        var root = new JsonObject { ["entries"] = entries };
        var temporary = _indexPath + ".tmp";
        File.WriteAllText(temporary, root.ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
        File.Move(temporary, _indexPath, overwrite: true);
    }

    /// <summary>
    /// Запись файла целиком: сначала во временный файл, затем переименование.
    /// После убийства процесса под именем куска остаётся либо целый файл, либо
    /// ничего — битый кусок не попадёт в сборку и будет скачан заново (AC-14).
    /// </summary>
    private static void WriteAtomic(string path, byte[] data)
    {
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, data);
        File.Move(temporary, path, overwrite: true);
    }

    private static long MeasureDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return 0;
        }

        long total = 0;
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            total += new FileInfo(file).Length;
        }

        return total;
    }

    private string PieceDirectory(string mediaId) => Path.Combine(_root, Sanitize(mediaId), "pieces");

    /// <summary>Идентификатор медиа используется как имя каталога: остаются только безопасные символы.</summary>
    private static string Sanitize(string value)
    {
        var chars = value.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray();
        return chars.Length == 0 ? "media" : new string(chars);
    }

    /// <summary>Часы по умолчанию, когда кэш создан вне состава зависимостей.</summary>
    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;

        public DateTimeOffset MonotonicUtcNow => DateTimeOffset.UtcNow;
    }
}
