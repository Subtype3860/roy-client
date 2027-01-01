namespace Roy.Core.Media;

/// <summary>
/// Правка кадра (§5.8, ME-01…ME-07): поворот, масштаб и область кадрирования.
/// Границы кадрирования — доли от 0 до 1 относительно исходника.
/// </summary>
public sealed record MediaEdit(
    int Rotation,
    double Scale,
    double CropLeft,
    double CropTop,
    double CropRight,
    double CropBottom)
{
    /// <summary>Правка без изменений: файл не трогаем.</summary>
    public static MediaEdit None { get; } = new(0, 1.0, 0, 0, 1, 1);

    /// <summary>Есть ли правки: без них исходник идёт в конвертацию как есть.</summary>
    public bool IsEmpty =>
        Rotation == 0
        && Math.Abs(Scale - 1.0) < 0.001
        && CropLeft <= 0.0
        && CropTop <= 0.0
        && CropRight >= 1.0
        && CropBottom >= 1.0;

    /// <summary>
    /// Приводит значения к допустимым: кадр не выходит за исходник,
    /// поворот кратен 90°, масштаб в разумных пределах.
    /// </summary>
    public MediaEdit Normalize()
    {
        var left = Math.Clamp(CropLeft, 0.0, 1.0);
        var top = Math.Clamp(CropTop, 0.0, 1.0);
        var right = Math.Clamp(CropRight, left + 0.01, 1.0);
        var bottom = Math.Clamp(CropBottom, top + 0.01, 1.0);

        var rotation = ((Rotation % 360) + 360) % 360;
        if (rotation is not (0 or 90 or 180 or 270))
        {
            rotation = 0;
        }

        return new MediaEdit(rotation, Math.Clamp(Scale, 0.1, 4.0), left, top, right, bottom);
    }
}

/// <summary>Исходник вложения с правкой кадра: байты файла и параметры правки.</summary>
public sealed record MediaSource(byte[] Content, MediaEdit Edit)
{
    public MediaSource(byte[] content)
        : this(content, MediaEdit.None)
    {
    }
}
