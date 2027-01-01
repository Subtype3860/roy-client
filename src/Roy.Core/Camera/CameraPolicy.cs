namespace Roy.Core.Camera;

/// <summary>
/// Правила работы с камерой, общие для всех платформ (§4.2, §4.3, §5.10):
/// экран камерой не считается, кадр поворачивается одинаково на всех ОС,
/// а размер кадра для звонка один и тот же.
/// </summary>
public static class CameraPolicy
{
    /// <summary>
    /// Признаки драйверов захвата экрана. §5.10 требует, чтобы в продукте
    /// демонстрация экрана отсутствовала, поэтому такой источник камерой не считается.
    /// </summary>
    private static readonly string[] ScreenCaptureMarkers =
    [
        "Microsoft WDM Image Capture",
        "Screen Capture",
        "Windows Screen Capture",
        "Захват экрана",
        "Virtual Camera",
        "OBS Virtual Camera",
        "Snap Camera",
    ];

    /// <summary>Ширина кадра для звонка: 640 точек (§5.10 — старт 480p, экран 16:9).</summary>
    public const int CallFrameWidth = 640;

    /// <summary>Высота кадра для звонка.</summary>
    public const int CallFrameHeight = 360;

    /// <summary>Драйвер захвата экрана — это не камера (§5.10).</summary>
    public static bool IsScreenCaptureDevice(string? deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName))
        {
            return false;
        }

        foreach (var marker in ScreenCaptureMarkers)
        {
            if (deviceName.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Камера для звонка: первая настоящая камера из списка. Источники захвата
    /// экрана пропускаются. Пустая строка — настоящих камер нет.
    /// </summary>
    public static string SelectDevice(IReadOnlyList<string> devices)
    {
        foreach (var device in devices)
        {
            if (!IsScreenCaptureDevice(device))
            {
                return device;
            }
        }

        return string.Empty;
    }

    /// <summary>Камера по индексу: пустая строка, если индекс недопустим или это захват экрана.</summary>
    public static string SelectDevice(IReadOnlyList<string> devices, int index)
    {
        if (index < 0 || index >= devices.Count)
        {
            return string.Empty;
        }

        var device = devices[index];
        return IsScreenCaptureDevice(device) ? string.Empty : device;
    }

    /// <summary>Поворот изображения на 90 градусов по часовой стрелке: BGRA, плотно.</summary>
    public static byte[] RotateBgra(byte[] source, int width, int height)
    {
        if (source.Length < width * height * 4 || width <= 0 || height <= 0)
        {
            return source;
        }

        var result = new byte[source.Length];

        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                // Поворот на 90° по часовой стрелке: пиксель (x, y) попадает
                // в позицию (height - 1 - y) новой строки x.
                var from = ((y * width) + x) * 4;
                var to = ((x * height) + (height - 1 - y)) * 4;
                result[to] = source[from];
                result[to + 1] = source[from + 1];
                result[to + 2] = source[from + 2];
                result[to + 3] = source[from + 3];
            }
        }

        return result;
    }
}
