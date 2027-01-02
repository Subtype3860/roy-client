using System.Security.Cryptography;

namespace Roy.Core.Media;

/// <summary>
/// Проверка целостности медиа по BEP 52.
/// Лист дерева Меркла — блок 16 КиБ (размер зафиксирован спецификацией), «piece length»
/// задаёт гранулярность кусков протокола: один кусок покрывает piece length / 16 КиБ листьев.
/// Правило дополнения нулевыми хешами подтверждено эталоном MonoTorrent 3.0.2 (PoC, §4.2).
/// </summary>
public static class MediaPieceHasher
{
    /// <summary>Размер листа дерева Меркла по BEP 52 — 16 КиБ.</summary>
    public const int LeafSize = 16 * 1024;

    /// <summary>Хеши листьев: блоки по 16 КиБ (последний блок может быть короче).</summary>
    public static IReadOnlyList<byte[]> ComputeLeaves(ReadOnlySpan<byte> data)
    {
        var leaves = new List<byte[]>();
        for (var offset = 0; offset < data.Length; offset += LeafSize)
        {
            var length = Math.Min(LeafSize, data.Length - offset);
            leaves.Add(SHA256.HashData(data.Slice(offset, length)));
        }

        if (leaves.Count == 0)
        {
            // Пустой файл: один пустой лист, чтобы дерево кусков оставалось определённым.
            leaves.Add(SHA256.HashData(ReadOnlySpan<byte>.Empty));
        }

        return leaves;
    }

    /// <summary>
    /// Корневой хеш дерева кусков (BEP 52): слой листьев дополняется нулевыми хешами
    /// до ближайшей степени двойки, затем пары объединяются SHA-256 от конкатенации.
    /// </summary>
    public static byte[] ComputeRoot(IReadOnlyList<byte[]> leaves)
    {
        if (leaves.Count == 0)
        {
            return SHA256.HashData(ReadOnlySpan<byte>.Empty);
        }

        // Слой кусков дополняется до степени двойки нулевыми хешами.
        var target = 1;
        while (target < leaves.Count)
        {
            target <<= 1;
        }

        var level = new List<byte[]>(leaves);
        while (level.Count < target)
        {
            level.Add(new byte[32]);
        }

        while (level.Count > 1)
        {
            var next = new List<byte[]>((level.Count + 1) / 2);
            for (var i = 0; i < level.Count; i += 2)
            {
                var buffer = new byte[level[i].Length + level[i + 1].Length];
                level[i].CopyTo(buffer, 0);
                level[i + 1].CopyTo(buffer, level[i].Length);
                next.Add(SHA256.HashData(buffer));
            }

            level = next;
        }

        return level[0];
    }

    /// <summary>Корневой хеш файла: дерево Меркла по листьям 16 КиБ (BEP 52).</summary>
    public static byte[] ComputeFileRoot(ReadOnlySpan<byte> data) => ComputeRoot(ComputeLeaves(data));

    /// <summary>
    /// Слой кусков протокола (BEP 52, «piece layers»): по одному хешу на каждые
    /// piece length байт. Хеш куска — корень поддерева из piece length / 16 КиБ листьев.
    /// Для файлов не больше piece length слой пуст (в BEP 52 слой описывает только файлы
    /// больше размера куска) — их целостность проверяется по полному SHA-256 файла.
    /// </summary>
    public static IReadOnlyList<byte[]> ComputePieceLayer(ReadOnlySpan<byte> data, int pieceLength)
    {
        ValidatePieceLength(pieceLength);

        if (data.Length <= pieceLength)
        {
            return Array.Empty<byte[]>();
        }

        var layer = new List<byte[]>();
        for (var offset = 0; offset < data.Length; offset += pieceLength)
        {
            var length = Math.Min(pieceLength, data.Length - offset);
            layer.Add(ComputeChunkHash(data.Slice(offset, length), pieceLength));
        }

        return layer;
    }

    /// <summary>
    /// Хеш принятого куска: корень поддерева из его блоков 16 КиБ, дополненных нулями
    /// до piece length / 16 KiБ листьев. Совпадает с хешем слоя для того же куска.
    /// </summary>
    public static byte[] ComputeChunkHash(ReadOnlySpan<byte> chunk, int pieceLength)
    {
        ValidatePieceLength(pieceLength);

        var target = pieceLength / LeafSize;
        var level = new List<byte[]>(ComputeLeaves(chunk));
        while (level.Count < target)
        {
            level.Add(new byte[32]);
        }

        while (level.Count > 1)
        {
            var next = new List<byte[]>((level.Count + 1) / 2);
            for (var i = 0; i < level.Count; i += 2)
            {
                var buffer = new byte[64];
                level[i].CopyTo(buffer, 0);
                level[i + 1].CopyTo(buffer, 32);
                next.Add(SHA256.HashData(buffer));
            }

            level = next;
        }

        return level[0];
    }

    /// <summary>Слой кусков и корневой хеш файла.</summary>
    public static (IReadOnlyList<byte[]> Pieces, byte[] Root) ComputeFile(ReadOnlySpan<byte> data, int pieceLength)
        => (ComputePieceLayer(data, pieceLength), ComputeFileRoot(data));

    /// <summary>
    /// Слой кусков из описания раздачи: base64, по 32 байта на хеш.
    /// Разбор подписанного описания — до проверки принятого файла (FE-02, §4.4).
    /// </summary>
    public static IReadOnlyList<byte[]> ParseLayer(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return [];
        }

        byte[] blob;
        try
        {
            blob = Convert.FromBase64String(value);
        }
        catch (FormatException)
        {
            throw new InvalidDataException("Слой кусков в описании раздачи неверен.");
        }

        if (blob.Length % 32 != 0)
        {
            throw new InvalidDataException("Слой кусков в описании раздачи неверен.");
        }

        var result = new List<byte[]>();
        for (var offset = 0; offset < blob.Length; offset += 32)
        {
            result.Add(blob.AsSpan(offset, 32).ToArray());
        }

        return result;
    }

    /// <summary>Проверка «piece length»: степень двойки и не меньше 16 КиБ (BEP 52).</summary>
    public static void ValidatePieceLength(int pieceLength)
    {
        if (pieceLength < LeafSize || (pieceLength & (pieceLength - 1)) != 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(pieceLength),
                pieceLength,
                "Длина куска должна быть степенью двойки и не меньше 16 КиБ (BEP 52).");
        }
    }
}
