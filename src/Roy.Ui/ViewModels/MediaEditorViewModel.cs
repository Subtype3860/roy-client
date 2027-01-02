using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Roy.Core.Media;

namespace Roy.Ui.ViewModels;

/// <summary>
/// Макет медиаредактора (§9.7, ME-01…ME-08): кадрирование, поворот и масштаб фото,
/// обрезка по времени, кадрирование, поворот и «Без звука» для видео.
/// Этап 1 — макет: параметры правки хранятся, сама конвертация — этап 2.
/// </summary>
public sealed partial class MediaEditorViewModel : ViewModelBase
{
    public const double PreviewWidth = 320;
    public const double PreviewHeight = 240;

    /// <summary>Поворот в градусах: 0, 90, 180 или 270.</summary>
    [ObservableProperty]
    private int _rotation;

    /// <summary>Масштаб кадра.</summary>
    [ObservableProperty]
    private double _scale = 1.0;

    [ObservableProperty]
    private double _cropLeft;

    [ObservableProperty]
    private double _cropTop;

    [ObservableProperty]
    private double _cropRight = 1.0;

    [ObservableProperty]
    private double _cropBottom = 1.0;

    /// <summary>Начало обрезки видео, секунды.</summary>
    [ObservableProperty]
    private double _trimStart;

    /// <summary>Конец обрезки видео, секунды.</summary>
    [ObservableProperty]
    private double _trimEnd = 30;

    /// <summary>Видео без звука (ME-07).</summary>
    [ObservableProperty]
    private bool _muted;

    /// <summary>Редактируется видео (иначе — фото).</summary>
    [ObservableProperty]
    private bool _isVideo;

    /// <summary>Исходник видео, секунд.</summary>
    [ObservableProperty]
    private double _sourceDuration = 30;

    /// <summary>Есть несохранённые изменения.</summary>
    [ObservableProperty]
    private bool _hasChanges;

    /// <summary>Запрос подтверждения выхода без применения (ME-08).</summary>
    [ObservableProperty]
    private bool _showCancelConfirm;

    /// <summary>Название редактируемого вложения.</summary>
    [ObservableProperty]
    private string _attachmentName = string.Empty;

    /// <summary>
    /// Исходный кадр, к которому возвращает «Сброс» (ME-08). Правка начинается
    /// с того, что было при открытии редактора, а не с пустого кадра по умолчанию.
    /// </summary>
    private EditSnapshot _original = EditSnapshot.Empty;

    /// <summary>Любое изменение параметров помечает правку как несохранённую.</summary>
    partial void OnRotationChanged(int value) => HasChanges = true;

    partial void OnScaleChanged(double value) => HasChanges = true;

    partial void OnCropLeftChanged(double value) => HasChanges = true;

    partial void OnCropTopChanged(double value) => HasChanges = true;

    partial void OnCropRightChanged(double value) => HasChanges = true;

    partial void OnCropBottomChanged(double value) => HasChanges = true;

    partial void OnTrimStartChanged(double value) => HasChanges = true;

    partial void OnTrimEndChanged(double value) => HasChanges = true;

    partial void OnMutedChanged(bool value) => HasChanges = true;

    [RelayCommand]
    private void RotateLeft() => Rotation = (Rotation + 270) % 360;

    [RelayCommand]
    private void RotateRight() => Rotation = (Rotation + 90) % 360;

    [RelayCommand]
    private void ZoomIn() => Scale = Math.Clamp(Scale + 0.1, 0.5, 3.0);

    [RelayCommand]
    private void ZoomOut() => Scale = Math.Clamp(Scale - 0.1, 0.5, 3.0);

    /// <summary>Сдвиг кадра обрезки по горизонтали.</summary>
    [RelayCommand]
    private void CropLeftBy()
    {
        var step = 0.05;
        var width = CropRight - CropLeft;
        CropLeft = Math.Clamp(CropLeft - step, 0, 1 - width);
        CropRight = CropLeft + width;
    }

    /// <summary>Сдвиг кадра обрезки по вертикали.</summary>
    [RelayCommand]
    private void CropUpBy()
    {
        var step = 0.05;
        var height = CropBottom - CropTop;
        CropTop = Math.Clamp(CropTop - step, 0, 1 - height);
        CropBottom = CropTop + height;
    }

    /// <summary>Возврат исходного кадра (ME-08).</summary>
    [RelayCommand]
    private void Reset()
    {
        Rotation = _original.Rotation;
        Scale = _original.Scale;
        CropLeft = _original.CropLeft;
        CropTop = _original.CropTop;
        CropRight = _original.CropRight;
        CropBottom = _original.CropBottom;
        TrimStart = _original.TrimStart;
        TrimEnd = _original.TrimEnd;
        Muted = _original.Muted;
        HasChanges = false;
    }

    /// <summary>Выход с подтверждением: «Отменить изменения?» (ME-08).</summary>
    [RelayCommand]
    private void RequestCancel()
    {
        if (HasChanges)
        {
            ShowCancelConfirm = true;
            return;
        }

        CancelConfirmed();
    }

    /// <summary>Подтверждение отмены изменений.</summary>
    [RelayCommand]
    private void ConfirmCancel()
    {
        ShowCancelConfirm = false;
        CancelConfirmed();
    }

    /// <summary>Возврат к редактированию без отмены.</summary>
    [RelayCommand]
    private void KeepEditing() => ShowCancelConfirm = false;

    /// <summary>Выход из редактора без применения.</summary>
    public void CancelConfirmed() => OnCancel?.Invoke();

    /// <summary>Применение правки к вложению.</summary>
    public void ApplyTo(AttachmentItem attachment)
    {
        attachment.Rotation = Rotation;
        attachment.Scale = Scale;
        attachment.CropLeft = CropLeft;
        attachment.CropTop = CropTop;
        attachment.CropRight = CropRight;
        attachment.CropBottom = CropBottom;
        attachment.TrimStart = TrimStart;
        attachment.TrimEnd = TrimEnd;
        attachment.Muted = Muted;
        attachment.IsVideo = IsVideo;

        HasChanges = false;
        OnApply?.Invoke(attachment);
    }

    /// <summary>Загрузка вложения в редактор.</summary>
    public void Load(AttachmentItem attachment)
    {
        _attachment = attachment;
        AttachmentName = attachment.Name;
        IsVideo = attachment.IsVideo;
        Rotation = attachment.Rotation;
        Scale = attachment.Scale;
        CropLeft = attachment.CropLeft;
        CropTop = attachment.CropTop;
        CropRight = attachment.CropRight;
        CropBottom = attachment.CropBottom;
        TrimStart = attachment.TrimStart;
        TrimEnd = attachment.TrimEnd;
        Muted = attachment.Muted;
        SourceDuration = attachment.Duration;
        HasChanges = false;
        ShowCancelConfirm = false;

        // Исходный кадр запоминается при открытии редактора: «Сброс» возвращает
        // именно его, а не пустой кадр по умолчанию.
        _original = Snapshot();
    }

    /// <summary>Снимок текущих параметров правки.</summary>
    private EditSnapshot Snapshot()
        => new(
            Rotation,
            Scale,
            CropLeft,
            CropTop,
            CropRight,
            CropBottom,
            TrimStart,
            TrimEnd,
            Muted,
            SourceDuration,
            IsVideo);

    public Action? OnCancel { get; set; }

    public Action<AttachmentItem>? OnApply { get; set; }

    private AttachmentItem? _attachment;

    /// <summary>Применение правки к редактируемому вложению.</summary>
    [RelayCommand]
    private void Apply()
    {
        if (_attachment is not null)
        {
            ApplyTo(_attachment);
        }
    }

    /// <summary>Подпись обрезки видео.</summary>
    public string TrimLabel => $"Обрезка {TrimStart:0.0}–{TrimEnd:0.0} с (длительность {TrimDuration:0.0} с)";

    /// <summary>Левая граница кадра обрезки в превью.</summary>
    public double PreviewLeft => CropLeft * PreviewWidth;

    /// <summary>Верхняя граница кадра обрезки в превью.</summary>
    public double PreviewTop => CropTop * PreviewHeight;

    /// <summary>Ширина кадра обрезки в превью.</summary>
    public double PreviewCropWidth => Math.Max(1, (CropRight - CropLeft) * PreviewWidth);

    /// <summary>Высота кадра обрезки в превью.</summary>
    public double PreviewCropHeight => Math.Max(1, (CropBottom - CropTop) * PreviewHeight);

    /// <summary>Длительность обрезки видео, секунды.</summary>
    public double TrimDuration => Math.Max(0, TrimEnd - TrimStart);

    /// <summary>Итог правок одной строкой.</summary>
    public string Summary => IsVideo
        ? $"Поворот {Rotation}°, кадр {CropLeft:0.00}–{CropRight:0.00}, время {TrimStart:0.0}–{TrimEnd:0.0} с"
          + (Muted ? ", без звука" : string.Empty)
        : $"Поворот {Rotation}°, масштаб {Scale:0.0}, кадр {CropLeft:0.00}–{CropRight:0.00}";
}

/// <summary>Исходный кадр редактора: к нему возвращает «Сброс» (ME-08).</summary>
public sealed record EditSnapshot(
    int Rotation,
    double Scale,
    double CropLeft,
    double CropTop,
    double CropRight,
    double CropBottom,
    double TrimStart,
    double TrimEnd,
    bool Muted,
    double SourceDuration,
    bool IsVideo)
{
    /// <summary>Пустой кадр: исходник без правок.</summary>
    public static EditSnapshot Empty { get; } = new(
        0,
        1.0,
        0,
        0,
        1.0,
        1.0,
        0,
        0,
        false,
        30,
        false);
}

/// <summary>Вложение новости: фото или видео с параметрами правки (CO-01).</summary>
public sealed partial class AttachmentItem : ObservableObject
{
    [ObservableProperty]
    private int _rotation;

    [ObservableProperty]
    private double _scale = 1.0;

    [ObservableProperty]
    private double _cropLeft;

    [ObservableProperty]
    private double _cropTop;

    [ObservableProperty]
    private double _cropRight = 1.0;

    [ObservableProperty]
    private double _cropBottom = 1.0;

    [ObservableProperty]
    private double _trimStart;

    [ObservableProperty]
    private double _trimEnd;

    [ObservableProperty]
    private bool _muted;

    [ObservableProperty]
    private bool _isVideo;

    public required string Id { get; init; }

    public required string Name { get; init; }

    /// <summary>Содержимое выбранного файла; null — вложение без файла (макет).</summary>
    public byte[]? Content { get; init; }

    /// <summary>Длительность исходного видео, секунды.</summary>
    public double Duration { get; init; } = 30;

    /// <summary>Параметры правки кадра для конвейера публикации (ME-01…ME-07).</summary>
    public MediaEdit ToEdit() => new(
        Rotation,
        Scale,
        CropLeft,
        CropTop,
        CropRight,
        CropBottom);

    /// <summary>
    /// Параметры правки времени для видео (ME-04): обрезка начала и конца
    /// и отключение звука. Границы — миллисекунды от начала ролика.
    /// </summary>
    public VideoEdit ToVideoEdit() => new(
        (long)(TrimStart * 1000),
        (long)(TrimEnd * 1000),
        Muted);

    public string KindLabel => IsVideo ? "Видео" : "Фото";

    /// <summary>Итог правок одной строкой.</summary>
    public string Summary => IsVideo
        ? $"поворот {Rotation}°, кадр {CropLeft:0.00}–{CropRight:0.00}, время {TrimStart:0.0}–{TrimEnd:0.0} с"
          + (Muted ? ", без звука" : string.Empty)
        : $"поворот {Rotation}°, кадр {CropLeft:0.00}–{CropRight:0.00}";
}
