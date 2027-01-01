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

    /// <summary>
    /// Файлы записей в памяти: какие куски приняты и какова длина собранного файла.
    /// Список читается с диска один раз на запись — иначе опрос приёма перечитывает
    /// каталог на каждом проходе и приём большого файла встаёт (AC-22).
    /// </summary>
    private readonly Dictionary<string, MediaState> _states = new(StringComparer.Ordinal);

    private readonly object _gate = new();

    /// <summary>Минимальный интервал между записями индекса (AC-22).</summary>
    private static readonly TimeSpan IndexWriteInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>Когда индекс писался последний раз.</summary>
    private DateTimeOffset _lastIndexWrite = DateTimeOffset.MinValue;

    public FileMediaCache(string root, IClock? clock = null)
    {
        _root = Path.Combine(root, "media");
        Directory.CreateDirectory(_root);
        _indexPath = Path.Combine(_root, "index.json");
        _clock = clock ?? new FixedClock();
        LoadIndex();
        RestoreFromDisk();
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
            var path = Path.Combine(directory, index.ToString("D6") + ".bin");
            var previous = File.Exists(path) ? new FileInfo(path).Length : 0;

            WriteAtomic(path, data);
            StateOf(mediaId).Pieces.Add(index);

            // Объём пересчитывается по изменению куска: каталог не перечитывается
            // целиком, иначе приём большого файла упирается в перебор файлов (AC-22).
            Adjust(mediaId, data.LongLength - previous);
        }
    }

    public byte[]? LoadPiece(string mediaId, int index)
    {
        lock (_gate)
        {
            var path = Path.Combine(PieceDirectory(mediaId), index.ToString("D6") + ".bin");
            if (File.Exists(path))
            {
                Touch(mediaId);
                return File.ReadAllBytes(path);
            }

            // Собранный файл заменяет куски: в кэше лежит одна копия, а кусок
            // для пира вырезается из файла (MD-05: занятое место не удваивается).
            return ReadSlice(mediaId, index);
        }
    }

    /// <summary>
    /// Есть ли кусок: проверка без чтения данных. Собранный файл заменяет куски,
    /// поэтому кусок вырезается из него (MD-05).
    /// </summary>
    public bool HasPiece(string mediaId, int index)
    {
        lock (_gate)
        {
            if (index < 0)
            {
                return false;
            }

            LoadState(mediaId);
            var state = StateOf(mediaId);

            if (state.FileLength > 0)
            {
                var entry = _entries.GetValueOrDefault(mediaId);
                if (entry is null || entry.PieceLength <= 0)
                {
                    return false;
                }

                return (long)index * entry.PieceLength < state.FileLength;
            }

            return state.Pieces.Contains(index);
        }
    }

    /// <summary>Состояние файлов записи: создаётся при первом обращении.</summary>
    private MediaState StateOf(string mediaId)
    {
        if (!_states.TryGetValue(mediaId, out var state))
        {
            state = new MediaState();
            _states[mediaId] = state;
        }

        return state;
    }

    /// <summary>
    /// Учёт восстанавливается по диску: индекс — копия, а не источник истины.
    /// После убийства процесса часть изменений в него не попала (AC-14).
    /// </summary>
    private void RestoreFromDisk()
    {
        foreach (var mediaId in _entries.Keys.ToList())
        {
            LoadState(mediaId);
            var state = StateOf(mediaId);
            var current = _entries[mediaId];

            var size = state.FileLength + state.PiecesBytes;

            // Принятый объём: на диске он точнее, но без файлов остаётся
            // учёт из индекса — прогресс не должен обнуляться (AC-14).
            var received = state.FileLength > 0
                ? state.FileLength
                : Math.Max(current.BytesReceived, state.PiecesBytes);

            _entries[mediaId] = current with { SizeBytes = size, BytesReceived = received };
        }

        SaveIndex(true);
    }

    /// <summary>Чтение состояния файлов записи с диска: один раз на запись.</summary>
    private void LoadState(string mediaId)
    {
        var state = StateOf(mediaId);
        if (state.Loaded)
        {
            return;
        }

        state.Loaded = true;

        var file = Path.Combine(_root, Sanitize(mediaId), "file.bin");
        if (File.Exists(file))
        {
            state.FileLength = new FileInfo(file).Length;
        }

        var directory = PieceDirectory(mediaId);
        if (!Directory.Exists(directory))
        {
            return;
        }

        foreach (var path in Directory.EnumerateFiles(directory, "*.bin"))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (int.TryParse(name, out var index))
            {
                state.Pieces.Add(index);
                state.PiecesBytes += new FileInfo(path).Length;
            }
        }
    }

    /// <summary>Сколько байт файла уже принято: из учёта, без чтения кусков.</summary>
    public long ReceivedBytes(string mediaId)
    {
        lock (_gate)
        {
            return _entries.GetValueOrDefault(mediaId)?.BytesReceived ?? 0;
        }
    }

    /// <summary>Кусок вырезается из собранного файла; null — файла нет.</summary>
    private byte[]? ReadSlice(string mediaId, int index)
    {
        var entry = _entries.GetValueOrDefault(mediaId);
        if (entry is null || entry.PieceLength <= 0 || index < 0)
        {
            return null;
        }

        var path = Path.Combine(_root, Sanitize(mediaId), "file.bin");
        if (!File.Exists(path))
        {
            return null;
        }

        var length = new FileInfo(path).Length;
        var offset = (long)index * entry.PieceLength;
        if (offset >= length)
        {
            return null;
        }

        var size = (int)Math.Min(entry.PieceLength, length - offset);
        var buffer = new byte[size];

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        stream.Seek(offset, SeekOrigin.Begin);
        stream.ReadExactly(buffer);

        Touch(mediaId);
        return buffer;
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
            var hadPiece = File.Exists(path);
            var removed = 0L;

            if (hadPiece)
            {
                removed = new FileInfo(path).Length;
                File.Delete(path);
            }

            // Собранный файл содержит этот кусок: он тоже становится негодным,
            // иначе куски вырезались бы из битого файла (AC-14).
            var file = Path.Combine(_root, Sanitize(mediaId), "file.bin");
            var hadFile = File.Exists(file);
            if (hadFile)
            {
                removed += new FileInfo(file).Length;
                File.Delete(file);
            }

            if (hadPiece || hadFile)
            {
                var state = StateOf(mediaId);
                state.Pieces.Remove(index);
                state.FileLength = 0;
                Adjust(mediaId, -removed);
            }
        }
    }

    public void SaveFile(string mediaId, byte[] content)
    {
        lock (_gate)
        {
            var directory = Path.Combine(_root, Sanitize(mediaId));
            Directory.CreateDirectory(directory);
            WriteAtomic(Path.Combine(directory, "file.bin"), content);

            // Куски раздачи заменяются собранным файлом: в кэше лежит одна копия,
            // а куски для пиров вырезаются из файла по запросу (MD-05).
            var pieces = Path.Combine(directory, "pieces");
            if (Directory.Exists(pieces))
            {
                Directory.Delete(pieces, recursive: true);
            }

            // Объём записи — размер файла: куски в ней больше не лежат.
            SetSize(mediaId, content.LongLength, important: true);

            var state = StateOf(mediaId);
            state.Pieces.Clear();
            state.Loaded = true;
            state.FileLength = content.LongLength;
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

    public void Track(
        string mediaId,
        MediaKind kind,
        long totalBytes,
        long receivedBytes,
        string channelId = "",
        int pieceLength = 0)
    {
        lock (_gate)
        {
            var current = _entries.GetValueOrDefault(mediaId);

            // Запись появилась впервые: объём снимается с диска один раз,
            // дальше он меняется по частям (AC-22).
            var size = current?.SizeBytes ?? MeasureDirectory(Path.Combine(_root, Sanitize(mediaId)));

            _entries[mediaId] = new MediaCacheEntry(
                mediaId,
                kind,
                size,
                receivedBytes,
                totalBytes,
                current?.BytesUploaded ?? 0,
                current?.LastAccessUtc ?? _clock.UtcNow,
                current?.Active ?? false)
            {
                ChannelId = string.IsNullOrEmpty(channelId) ? current?.ChannelId ?? string.Empty : channelId,
                PieceLength = pieceLength > 0 ? pieceLength : current?.PieceLength ?? 0,
            };

            SaveIndex(true);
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
            SaveIndex(true);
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
            _states.Remove(mediaId);
            if (existed || removed)
            {
                SaveIndex(true);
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
                _states.Remove(victim.MediaId);
            }

            if (victims.Count > 0)
            {
                SaveIndex(true);
            }

            return freed;
        }
    }

    /// <summary>
    /// Изменение объёма записи: размер пересчитывается по частям, без обхода
    /// каталога — иначе приём большого файла упирается в перебор файлов (AC-22).
    /// </summary>
    private void Adjust(string mediaId, long delta)
    {
        var current = _entries.GetValueOrDefault(mediaId);
        SetSize(mediaId, (current?.SizeBytes ?? 0) + delta);
    }

    /// <summary>Объём записи: обновляется частями, без обхода каталога (AC-22).</summary>
    private void SetSize(string mediaId, long size, bool important = false)
    {
        var current = _entries.GetValueOrDefault(mediaId);

        _entries[mediaId] = new MediaCacheEntry(
            mediaId,
            current?.Kind ?? MediaKind.Photo,
            Math.Max(0, size),
            current?.BytesReceived ?? 0,
            current?.BytesTotal ?? 0,
            current?.BytesUploaded ?? 0,
            _clock.UtcNow,
            current?.Active ?? false)
        {
            ChannelId = current?.ChannelId ?? string.Empty,
            PieceLength = current?.PieceLength ?? 0,
        };

        SaveIndex(important);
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
                var pieceLength = value["pieceLength"]?.GetValue<int>() ?? 0;

                // Активная загрузка не переживает перезапуск: после убийства процесса
                // флаг снимается, иначе запись навсегда осталась бы невытесняемой (AC-14).
                staleActive |= active;

                _entries[mediaId] = new MediaCacheEntry(
                    mediaId, kind, size, received, total, uploaded, lastAccess, Active: false)
                {
                    ChannelId = channelId,
                    PieceLength = pieceLength,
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

    /// <summary>
    /// Индекс пишется не чаще раза в <see cref="IndexWriteInterval"/>: иначе приём
    /// большого файла упирается в перепись индекса на каждый кусок (AC-22).
    /// Важные изменения (новая запись, вытеснение, активный просмотр) пишутся сразу.
    /// </summary>
    private void SaveIndex(bool important = false)
    {
        if (!important && DateTimeOffset.UtcNow - _lastIndexWrite < IndexWriteInterval)
        {
            return;
        }

        _lastIndexWrite = DateTimeOffset.UtcNow;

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
                ["pieceLength"] = entry.PieceLength,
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

    /// <summary>Файлы записи: принятые куски и длина собранного файла.</summary>
    private sealed class MediaState
    {
        /// <summary>Номера кусков, лежащих на диске.</summary>
        public HashSet<int> Pieces { get; } = [];

        /// <summary>Объём принятых кусков на диске, байт.</summary>
        public long PiecesBytes { get; set; }

        /// <summary>Состояние прочитано с диска.</summary>
        public bool Loaded { get; set; }

        /// <summary>Длина собранного файла; ноль — файла нет.</summary>
        public long FileLength { get; set; }
    }

    /// <summary>Часы по умолчанию, когда кэш создан вне состава зависимостей.</summary>
    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;

        public DateTimeOffset MonotonicUtcNow => DateTimeOffset.UtcNow;
    }
}
