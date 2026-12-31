using Roy.Application.Abstractions;

namespace Roy.Infrastructure.Storage;

/// <summary>
/// Медиакэш устройства (§5.6): куски раздачи и собранные проверенные файлы
/// в приватном каталоге данных приложения.
/// </summary>
public sealed class FileMediaCache : IMediaCache
{
    private readonly string _root;

    public FileMediaCache(string root)
    {
        _root = Path.Combine(root, "media");
        Directory.CreateDirectory(_root);
    }

    public void SavePiece(string mediaId, int index, byte[] data)
    {
        var directory = PieceDirectory(mediaId);
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, index.ToString("D6") + ".bin"), data);
    }

    public byte[]? LoadPiece(string mediaId, int index)
    {
        var path = Path.Combine(PieceDirectory(mediaId), index.ToString("D6") + ".bin");
        return File.Exists(path) ? File.ReadAllBytes(path) : null;
    }

    public void SaveFile(string mediaId, byte[] content)
    {
        var directory = Path.Combine(_root, Sanitize(mediaId));
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, "file.bin"), content);
    }

    public byte[]? LoadFile(string mediaId)
    {
        var path = Path.Combine(_root, Sanitize(mediaId), "file.bin");
        return File.Exists(path) ? File.ReadAllBytes(path) : null;
    }

    private string PieceDirectory(string mediaId) => Path.Combine(_root, Sanitize(mediaId), "pieces");

    /// <summary>Идентификатор медиа используется как имя каталога: остаются только безопасные символы.</summary>
    private static string Sanitize(string value)
    {
        var chars = value.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray();
        return chars.Length == 0 ? "media" : new string(chars);
    }
}
