using Roy.Application.Abstractions;

namespace Roy.Infrastructure.Media;

/// <summary>
/// Источник файла для встроенного плеера (PL-02): локальный кэш раздачи P2P.
/// Файл открыт на чтение и общий доступ: пока докачиваются куски, размер растёт.
/// </summary>
public sealed class FileMediaPlaybackSource : IMediaPlaybackSource, IDisposable
{
    private readonly FileStream _stream;
    private readonly long _totalBytes;

    /// <summary>
    /// Файл читается из потока декодирования, а перемотка идёт из интерфейса:
    /// чтение защищено замком, иначе поиск и чтение путаются между собой.
    /// </summary>
    private readonly object _gate = new();

    /// <param name="path">Путь к файлу в локальном кэше.</param>
    /// <param name="totalBytes">Ожидаемый объём файла; 0 — неизвестен.</param>
    public FileMediaPlaybackSource(string path, long totalBytes = 0)
    {
        _stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        _totalBytes = totalBytes;
    }

    /// <summary>Сколько байт уже лежит на устройстве.</summary>
    public long AvailableBytes => _stream.Length;

    /// <summary>Полный объём файла, если он известен.</summary>
    public long TotalBytes => _totalBytes > 0 ? _totalBytes : _stream.Length;

    public byte[] Read(long offset, int length)
    {
        if (offset < 0 || length <= 0 || offset >= _stream.Length)
        {
            return [];
        }

        var count = (int)Math.Min(length, _stream.Length - offset);
        var buffer = new byte[count];

        lock (_gate)
        {
            _stream.Seek(offset, SeekOrigin.Begin);
            var read = _stream.Read(buffer, 0, count);
            return read == count ? buffer : buffer[..read];
        }
    }

    public void Dispose() => _stream.Dispose();
}
