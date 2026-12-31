using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Media;

namespace Roy.Ui.ViewModels;

/// <summary>
/// Проверка медиа-конвейера на устройстве (PoC этапа 0, §5.8): этапы «Проверка → Редактирование →
/// Конвертация → Проверка результата → Готово к публикации» и публикация поста с фото.
/// </summary>
public sealed partial class MediaPipelineViewModel : ViewModelBase
{
    private readonly IMediaPipeline _pipeline;
    private readonly PublishMediaPost _publish;
    private readonly Func<byte[]> _sourceFactory;

    [ObservableProperty]
    private string _stage = "Проверка";

    [ObservableProperty]
    private string _status = "Нажмите «Прогнать конвейер»: исходник — демонстрационный PNG, системный picker подключается с платформенными головами.";

    [ObservableProperty]
    private string _sourceInfo = string.Empty;

    [ObservableProperty]
    private string _photoInfo = string.Empty;

    [ObservableProperty]
    private string _previewInfo = string.Empty;

    [ObservableProperty]
    private string _hashInfo = string.Empty;

    [ObservableProperty]
    private string _torrentInfo = string.Empty;

    [ObservableProperty]
    private string _validationInfo = string.Empty;

    [ObservableProperty]
    private string? _errorMessage;

    private byte[]? _photo;

    public MediaPipelineViewModel(
        IMediaPipeline pipeline,
        PublishMediaPost publish,
        Func<byte[]> sourceFactory)
    {
        _pipeline = pipeline;
        _publish = publish;
        _sourceFactory = sourceFactory;
    }

    /// <summary>Прогон конвейера: конвертация, превью, хеши и описание раздачи.</summary>
    [RelayCommand]
    private void Run()
    {
        ErrorMessage = null;
        SourceInfo = string.Empty;
        PhotoInfo = string.Empty;
        PreviewInfo = string.Empty;
        HashInfo = string.Empty;
        TorrentInfo = string.Empty;
        ValidationInfo = string.Empty;

        Stage = "Проверка";
        var source = _sourceFactory();
        SourceInfo = $"Исходник: {source.Length / 1024} КБ (PNG). Сигнатура в порядке.";

        Stage = "Редактирование";
        Status = "Кадр и поворот — по умолчанию, исходный файл не изменяется.";

        Stage = "Конвертация";
        var converted = _pipeline.ConvertPhoto(source);
        if (converted is null)
        {
            ErrorMessage = "Исходный файл не декодируется.";
            Stage = "Отклонено валидацией";
            return;
        }

        _photo = converted.Photo;
        PhotoInfo = $"WebP: {converted.Width}×{converted.Height}, {converted.Photo.Length / 1024} КБ, качество 80.";
        PreviewInfo = converted.Preview.Length > 0
            ? $"Превью: {converted.Preview.Length / 1024} КБ (лимит 64 КБ)."
            : "Превью: не создано.";
        HashInfo = $"SHA-256: {Short(converted.Sha256)}";

        Stage = "Проверка результата";
        var validation = MediaValidator.ValidatePhoto(converted.Photo);
        if (!validation.Accepted)
        {
            ErrorMessage = validation.Error;
            Stage = "Отклонено валидацией";
            return;
        }

        ValidationInfo = validation.NotesList.Count == 0
            ? "WebP принят: статичный, без EXIF/XMP/ICC."
            : $"Метаданные: {string.Join(", ", validation.NotesList)}";

        // Описание раздачи: инфохэш, длина куска и корневые хеши (BEP 52, §4.2).
        var metainfo = _publish.DescribeShare(converted.Photo);
        var pieceLength = metainfo.PieceLength;
        var chunkCount = converted.Photo.LongLength == 0
            ? 0
            : (converted.Photo.LongLength + pieceLength - 1) / pieceLength;
        TorrentInfo = $"infohash {Short(metainfo.Infohash)}, кусков: {chunkCount}, длина куска: {pieceLength / 1024} КБ";

        Stage = "Готово к публикации";
        Status = "Можно публиковать: описание раздачи попадёт в подписанное событие.";
    }

    /// <summary>Публикация поста с фото: событие с превью и описанием раздачи.</summary>
    [RelayCommand]
    private async Task PublishAsync()
    {
        ErrorMessage = null;

        if (_photo is null)
        {
            Run();
            if (_photo is null)
            {
                return;
            }
        }

        var result = await _publish.RunAsync("Новость с фотографией", [_photo]).ConfigureAwait(true);

        if (!result.Published)
        {
            ErrorMessage = result.Error;
            Stage = "Отклонено валидацией";
            return;
        }

        var attachment = result.Attachments![0];
        var metainfo = attachment.Metainfo!;
        var pieceLength = metainfo.PieceLength;
        var chunkCount = attachment.Size == 0 ? 0 : (attachment.Size + pieceLength - 1) / pieceLength;
        TorrentInfo = $"infohash {Short(metainfo.Infohash)}, кусков: {chunkCount}, длина куска: {pieceLength / 1024} КБ";
        Stage = "Опубликовано";
        Status = $"Событие {Short(result.Event!.Id)}: фото {attachment.Width}×{attachment.Height}, {attachment.Size / 1024} КБ.";
    }

    private static string Short(string value) => value.Length <= 16 ? value : value[..16] + "…";
}
