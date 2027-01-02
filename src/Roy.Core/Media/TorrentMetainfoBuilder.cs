using System.Security.Cryptography;
using System.Text;

namespace Roy.Core.Media;

/// <summary>
/// Торрент v2 (BEP 52): стандартное описание медиаобъекта.
/// <code>
/// info = { "meta version": 2, "name": …, "piece length": …, "file tree": { путь: { "": { "length", "pieces root" } } } }
/// верхний уровень .torrent = { "info": info, "piece layers": { корень файла: хеши слоя } }
/// </code>
/// Инфохэш v2 — SHA-256 от bencode-представления info (BEP 52, §4.2).
/// </summary>
public static class TorrentMetainfoBuilder
{
    /// <summary>Максимум файлов в торренте (§4.4).</summary>
    public const int MaxFiles = 32;

    /// <summary>Максимальная глубина пути (§4.4).</summary>
    public const int MaxPathDepth = 4;

    /// <summary>Максимальная длина имени в байтах (§4.4).</summary>
    public const int MaxNameBytes = 255;

    /// <summary>Собирает описание медиаобъекта: один или несколько файлов.</summary>
    public static TorrentBuildResult Build(
        string name,
        IReadOnlyList<(string Name, byte[] Content)> files,
        int pieceLength = MediaLimits.DefaultPieceLength)
    {
        ValidateName(name);

        if (files.Count == 0)
        {
            throw new ArgumentException("Медиаобъект должен содержать хотя бы один файл.", nameof(files));
        }

        if (files.Count > MaxFiles)
        {
            throw new ArgumentException("В торренте не больше 32 файлов (§4.4).", nameof(files));
        }

        MediaPieceHasher.ValidatePieceLength(pieceLength);

        var entries = new List<TorrentBuildEntry>();
        var paths = new List<IReadOnlyList<string>>();
        var allLeaves = new List<byte[]>();

        foreach (var (fileName, content) in files)
        {
            var path = ValidatePath(fileName);
            var leaves = MediaPieceHasher.ComputeLeaves(content);

            entries.Add(new TorrentBuildEntry(
                fileName,
                content.LongLength,
                MediaPieceHasher.ComputeRoot(leaves),
                MediaPieceHasher.ComputePieceLayer(content, pieceLength)));

            paths.Add(path);
            allLeaves.AddRange(leaves);
        }

        var info = BuildInfo(name, pieceLength, entries, paths);
        var infoBytes = Bencode.Encode(info);
        var infohash = Convert.ToHexString(SHA256.HashData(infoBytes)).ToLowerInvariant();

        return new TorrentBuildResult(
            name,
            infohash,
            pieceLength,
            Convert.ToHexString(MediaPieceHasher.ComputeRoot(allLeaves)).ToLowerInvariant(),
            entries,
            infoBytes);
    }

    /// <summary>
    /// Полный файл .torrent: info и «piece layers» (BEP 52). Слой включает только файлы
    /// больше размера куска — как требует спецификация.
    /// </summary>
    public static byte[] BuildTorrent(TorrentBuildResult result)
    {
        var paths = result.Files.Select(f => ValidatePath(f.Name)).ToList();
        var info = BuildInfo(result.Name, (int)result.PieceLength, result.Files, paths);

        var layers = new Bencode.BencodeBinaryDict();
        foreach (var file in result.Files)
        {
            if (file.Pieces.Count == 0)
            {
                continue;
            }

            layers.Add(file.PiecesRoot, file.Pieces.SelectMany(p => p).ToArray());
        }

        var top = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["info"] = info,
            ["piece layers"] = layers,
        };

        return Bencode.Encode(top);
    }

    /// <summary>
    /// Полный файл .torrent, собранный из подписанного описания раздачи (§4.2).
    /// Описание — это тот же словарь info, из которого вычислен инфохэш, поэтому
    /// инфохэш собранного файла совпадает по построению (BEP 52).
    /// </summary>
    public static byte[] BuildTorrent(TorrentMetainfo metainfo)
    {
        var entries = BuildEntries(metainfo);
        var info = BuildInfo(metainfo.Name, (int)metainfo.PieceLength, entries, Paths(entries));

        var layers = new Bencode.BencodeBinaryDict();
        foreach (var file in entries)
        {
            if (file.Pieces.Count == 0)
            {
                continue;
            }

            layers.Add(file.PiecesRoot, file.Pieces.SelectMany(p => p).ToArray());
        }

        var top = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["info"] = info,
            ["piece layers"] = layers,
        };

        return Bencode.Encode(top);
    }

    /// <summary>
    /// Инфохэш подписанного описания: SHA-256 от bencode-представления info (BEP 52).
    /// Считается тем же кодом, что и при публикации, — расхождение невозможно.
    /// </summary>
    public static string ComputeInfohash(TorrentMetainfo metainfo)
    {
        var entries = BuildEntries(metainfo);
        var info = BuildInfo(metainfo.Name, (int)metainfo.PieceLength, entries, Paths(entries));

        return Convert.ToHexString(SHA256.HashData(Bencode.Encode(info))).ToLowerInvariant();
    }

    /// <summary>Файлы подписанного описания приводятся к виду сборки торрента.</summary>
    private static List<TorrentBuildEntry> BuildEntries(TorrentMetainfo metainfo)
    {
        if (metainfo.Files.Count == 0)
        {
            throw new InvalidDataException("Описание раздачи не содержит файлов.");
        }

        MediaPieceHasher.ValidatePieceLength((int)metainfo.PieceLength);

        var entries = new List<TorrentBuildEntry>();
        foreach (var file in metainfo.Files)
        {
            entries.Add(new TorrentBuildEntry(
                file.Name,
                file.Size,
                ParseRoot(file.PiecesRoot),
                MediaPieceHasher.ParseLayer(file.PieceLayer)));
        }

        return entries;
    }

    /// <summary>Пути файлов описания: те же, что и при сборке торрента.</summary>
    private static IReadOnlyList<IReadOnlyList<string>> Paths(IReadOnlyList<TorrentBuildEntry> entries)
        => entries.Select(f => ValidatePath(f.Name)).ToList();

    /// <summary>Корневой хеш файла из описания: шестнадцатеричная строка.</summary>
    private static byte[] ParseRoot(string value)
    {
        try
        {
            return Convert.FromHexString(value);
        }
        catch (FormatException)
        {
            throw new InvalidDataException("Корневой хеш файла в описании раздачи неверен.");
        }
    }
    private static Dictionary<string, object> BuildInfo(
        string name,
        int pieceLength,
        IReadOnlyList<TorrentBuildEntry> entries,
        IReadOnlyList<IReadOnlyList<string>> paths)
    {
        var tree = new Dictionary<string, object>(StringComparer.Ordinal);
        for (var index = 0; index < entries.Count; index++)
        {
            InsertIntoTree(tree, paths[index], entries[index].Size, entries[index].PiecesRoot);
        }

        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["meta version"] = 2L,
            ["name"] = name,
            ["piece length"] = (long)pieceLength,
            ["file tree"] = tree,
        };
    }

    private static void InsertIntoTree(
        Dictionary<string, object> tree,
        IReadOnlyList<string> path,
        long length,
        byte[] piecesRoot)
    {
        var current = tree;
        for (var index = 0; index < path.Count - 1; index++)
        {
            if (!current.TryGetValue(path[index], out var child) || child is not Dictionary<string, object> childMap)
            {
                childMap = new Dictionary<string, object>(StringComparer.Ordinal);
                current[path[index]] = childMap;
            }

            current = childMap;
        }

        current[path[^1]] = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            [""] = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["length"] = length,
                ["pieces root"] = new Bencode.BencodeRaw(piecesRoot),
            },
        };
    }

    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Имя медиаобъекта недопустимо.", nameof(name));
        }

        if (Encoding.UTF8.GetByteCount(name) > MaxNameBytes)
        {
            throw new ArgumentException("Имя длиннее 255 байт (§4.4).", nameof(name));
        }
    }

    private static IReadOnlyList<string> ValidatePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Путь файла недопустим.", nameof(path));
        }

        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            throw new ArgumentException("Путь файла недопустим.", nameof(path));
        }

        if (parts.Length > MaxPathDepth)
        {
            throw new ArgumentException("Глубина пути больше 4 (§4.4).", nameof(path));
        }

        foreach (var part in parts)
        {
            if (Encoding.UTF8.GetByteCount(part) > MaxNameBytes)
            {
                throw new ArgumentException("Имя файла длиннее 255 байт (§4.4).", nameof(path));
            }

            if (part is "." or "..")
            {
                throw new ArgumentException("Путь не должен содержать '.' или '..'.", nameof(path));
            }

            // Имя файла не должно содержать разделителей пути и служебных символов:
            // иначе файл раздачи оказался бы вне своего каталога (AC-13).
            if (part.Contains('\\') || part.Contains(':') || part.Any(char.IsControl))
            {
                throw new ArgumentException("Имя файла содержит недопустимые символы.", nameof(path));
            }
        }

        return parts;
    }
}

/// <summary>Файл в торренте: размер, корневой хеш кусков и хеши слоя (BEP 52).</summary>
public sealed record TorrentBuildEntry(
    string Name,
    long Size,
    byte[] PiecesRoot,
    IReadOnlyList<byte[]> Pieces);

/// <summary>Результат сборки торрента v2.</summary>
public sealed record TorrentBuildResult(
    string Name,
    string Infohash,
    long PieceLength,
    string RootHash,
    IReadOnlyList<TorrentBuildEntry> Files,
    byte[] InfoBytes);

/// <summary>Бенкод: словарь, список, целое, строка и двоичные данные.</summary>
public static class Bencode
{
    /// <summary>Двоичные данные внутри bencode: ключи словарей сортируются, значения — нет.</summary>
    public sealed class BencodeRaw
    {
        public BencodeRaw(byte[] value) => Value = value;

        public byte[] Value { get; }
    }

    /// <summary>Словарь с двоичными ключами (например, «piece layers» в BEP 52).</summary>
    public sealed class BencodeBinaryDict
    {
        private readonly List<KeyValuePair<byte[], object>> _entries = new();

        public IReadOnlyList<KeyValuePair<byte[], object>> Entries => _entries;

        public void Add(byte[] key, object value) => _entries.Add(new KeyValuePair<byte[], object>(key, value));
    }

    public static byte[] Encode(object? value)
    {
        using var stream = new MemoryStream();
        Write(stream, value);
        return stream.ToArray();
    }

    private static void Write(Stream stream, object? value)
    {
        switch (value)
        {
            case null:
                return;

            case BencodeRaw raw:
                WriteBytes(stream, raw.Value);
                return;

            case BencodeBinaryDict binary:
                stream.Write(Encoding.ASCII.GetBytes("d"));
                foreach (var entry in binary.Entries.OrderBy(e => e.Key, ByteComparer.Instance))
                {
                    WriteBytes(stream, entry.Key);
                    Write(stream, entry.Value);
                }

                stream.Write(Encoding.ASCII.GetBytes("e"));
                return;

            case byte[] bytes:
                WriteBytes(stream, bytes);
                return;

            case string text:
                WriteBytes(stream, Encoding.UTF8.GetBytes(text));
                return;

            case int number:
                Write(stream, (long)number);
                return;

            case long number:
                stream.Write(Encoding.ASCII.GetBytes("i" + number.ToString(System.Globalization.CultureInfo.InvariantCulture) + "e"));
                return;

            case IDictionary<string, object> dictionary:
                stream.Write(Encoding.ASCII.GetBytes("d"));
                foreach (var key in dictionary.Keys.OrderBy(k => Encoding.UTF8.GetBytes(k), ByteComparer.Instance))
                {
                    WriteBytes(stream, Encoding.UTF8.GetBytes(key));
                    Write(stream, dictionary[key]);
                }

                stream.Write(Encoding.ASCII.GetBytes("e"));
                return;

            case IEnumerable<object> list:
                stream.Write(Encoding.ASCII.GetBytes("l"));
                foreach (var item in list)
                {
                    Write(stream, item);
                }

                stream.Write(Encoding.ASCII.GetBytes("e"));
                return;

            default:
                throw new ArgumentException($"Тип {value.GetType().Name} не поддерживается bencode.", nameof(value));
        }
    }

    /// <summary>
    /// Разбор bencode: словарь, список, целое, строка и двоичные данные.
    /// Ключи словарей возвращаются строками в кодировке Latin-1 — так байты ключа сохраняются
    /// без потерь (для «piece layers» ключ — это двоичный корень Меркла).
    /// </summary>
    public static object? Decode(byte[] data)
    {
        var offset = 0;
        return DecodeValue(data, ref offset);
    }

    private static object? DecodeValue(byte[] data, ref int offset)
    {
        if (offset >= data.Length)
        {
            throw new FormatException("Неожиданный конец bencode.");
        }

        var marker = (char)data[offset];

        switch (marker)
        {
            case 'i':
            {
                offset++;
                var end = Array.IndexOf(data, (byte)'e', offset);
                if (end < 0)
                {
                    throw new FormatException("Число bencode не закрыто.");
                }

                var text = Encoding.ASCII.GetString(data, offset, end - offset);
                offset = end + 1;
                return long.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
            }

            case 'l':
            {
                offset++;
                var list = new List<object?>();
                while (offset < data.Length && data[offset] != (byte)'e')
                {
                    list.Add(DecodeValue(data, ref offset));
                }

                offset++;
                return list;
            }

            case 'd':
            {
                offset++;
                var dictionary = new SortedDictionary<string, object?>(StringComparer.Ordinal);
                while (offset < data.Length && data[offset] != (byte)'e')
                {
                    var key = DecodeValue(data, ref offset);
                    var value = DecodeValue(data, ref offset);
                    dictionary[ToKey(key)] = value;
                }

                offset++;
                return dictionary;
            }

            default:
            {
                var colon = Array.IndexOf(data, (byte)':', offset);
                if (colon < 0)
                {
                    throw new FormatException("Строка bencode не содержит длину.");
                }

                var lengthText = Encoding.ASCII.GetString(data, offset, colon - offset);
                var length = int.Parse(lengthText, System.Globalization.CultureInfo.InvariantCulture);
                offset = colon + 1;

                if (offset + length > data.Length)
                {
                    throw new FormatException("Строка bencode обрезана.");
                }

                var bytes = data.AsSpan(offset, length).ToArray();
                offset += length;
                return bytes;
            }
        }
    }

    private static string ToKey(object? key) => key switch
    {
        byte[] bytes => Encoding.Latin1.GetString(bytes),
        _ => string.Empty,
    };

    private static void WriteBytes(Stream stream, byte[] bytes)
    {
        stream.Write(Encoding.ASCII.GetBytes(bytes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":"));
        stream.Write(bytes);
    }

    private sealed class ByteComparer : IComparer<byte[]>
    {
        public static readonly ByteComparer Instance = new();

        public int Compare(byte[]? x, byte[]? y)
        {
            if (x is null || y is null)
            {
                return 0;
            }

            var length = Math.Min(x.Length, y.Length);
            for (var i = 0; i < length; i++)
            {
                if (x[i] != y[i])
                {
                    return x[i].CompareTo(y[i]);
                }
            }

            return x.Length.CompareTo(y.Length);
        }
    }
}
