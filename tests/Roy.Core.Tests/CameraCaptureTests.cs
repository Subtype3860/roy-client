using System.Diagnostics;
using System.Runtime.Versioning;
using Roy.Platform.Desktop;

namespace Roy.Core.Tests;

/// <summary>
/// Модуль захвата камеры на Windows (§4.2, §5.10): перечисление устройств через
/// Media Foundation, запрет считать захват экрана камерой и чтение настоящего кадра.
/// </summary>
public sealed class CameraCaptureTests
{
    /// <summary>§5.10: в продукте демонстрация экрана отсутствует.</summary>
    [Fact]
    public void Захват_экрана_не_считается_камерой()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.True(DesktopCameraCapture.IsScreenCapture("Microsoft WDM Image Capture (Win32)"));
        Assert.True(DesktopCameraCapture.IsScreenCapture("Windows Screen Capture"));
        Assert.True(DesktopCameraCapture.IsScreenCapture("Захват экрана"));
        Assert.False(DesktopCameraCapture.IsScreenCapture("HD User Facing"));
        Assert.False(DesktopCameraCapture.IsScreenCapture("Integrated Webcam"));
    }

    /// <summary>В списке камер не должно быть драйверов захвата экрана.</summary>
    [Fact]
    public void Список_камер_не_содержит_захвата_экрана()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var capture = new DesktopCameraCapture();

        // Устройства перечисляются в фоне: список проверяем после перечисления.
        WaitForEnumeration(capture, TimeSpan.FromSeconds(90));

        foreach (var device in capture.Devices)
        {
            Assert.False(
                DesktopCameraCapture.IsScreenCapture(device),
                $"Драйвер захвата экрана попал в список камер: {device}");
        }
    }

    /// <summary>
    /// Перечисление камер не должно задерживать запуск приложения: модуль создаётся
    /// сразу, а устройство ищется в фоне. Раньше создание модуля ждало перечисления, из-за чего запуск задерживался.
    /// </summary>
    [Fact]
    public void Создание_модуля_камеры_не_ждёт_перечисления()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var stopwatch = Stopwatch.StartNew();

        using var capture = new DesktopCameraCapture();

        stopwatch.Stop();

        Assert.True(
            stopwatch.ElapsedMilliseconds < 1000,
            $"Создание модуля камеры ждало перечисления: {stopwatch.ElapsedMilliseconds} мс.");
    }

    /// <summary>
    /// Фоновое перечисление завершается, и устройство попадает в список.
    /// </summary>
    [Fact]
    public void Перечисление_камер_завершается_в_фоне()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var capture = new DesktopCameraCapture();

        WaitForEnumeration(capture, TimeSpan.FromSeconds(90));

        Assert.True(capture.IsReady, "Фоновое перечисление камер не завершилось.");
    }

    /// <summary>
    /// Настоящая камера отдаёт кадр: если устройства на машине нет, проверка
    /// пропускается — это не дефект, а отсутствие оборудования.
    /// </summary>
    [Fact]
    public void Камера_отдаёт_кадр()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var devices = DesktopCameraCapture.ListDevices();

        if (devices.Count == 0)
        {
            // Камеры на машине нет: проверять нечего.
            return;
        }

        using var capture = new DesktopCameraCapture();

        if (!capture.Start(0))
        {
            // Windows может запретить доступ к устройству: это ограничение системы,
            // а не дефект продукта, поэтому проверка пропускается с указанием кода.
            if (capture.LastStartError == unchecked((int)0x80070005))
            {
                Assert.Skip(
                    "Windows запретила доступ к камере (E_ACCESSDENIED, 0x80070005): "
                    + "проверка настоящего кадра пропущена.");

                return;
            }

            Assert.Fail(
                "Камера не запустилась: устройство перечислено, но система не дала его открыть. "
                + $"Код ошибки: {capture.LastStartErrorText}");
        }

        byte[] pixels = [];
        var width = 0;
        var height = 0;
        var deadline = DateTime.UtcNow.AddSeconds(10);

        while (DateTime.UtcNow < deadline && pixels.Length == 0)
        {
            if (capture.TryCapture(out pixels, out width, out height))
            {
                break;
            }

            Thread.Sleep(100);
        }

        Assert.NotEmpty(pixels);
        Assert.True(width > 0);
        Assert.True(height > 0);
        Assert.Equal(width * height * 4, pixels.Length);

        // Кадр с настоящей камеры не одноцветный: в нём есть разброс яркости.
        var first = pixels[0];
        var differs = false;

        for (var i = 0; i < pixels.Length && !differs; i += 4)
        {
            if (pixels[i] != first || pixels[i + 1] != first || pixels[i + 2] != first)
            {
                differs = true;
            }
        }

        Assert.True(differs, "Кадр одноцветный: камера отдаёт пустой кадр.");
    }

    /// <summary>
    /// Коды конкуренции за камеру опознаются верно, а отказ системы (0x80070005) —
    /// нет: запрет системы не проходит со временем, и повторять его бессмысленно.
    /// </summary>
[Fact]
    [SupportedOSPlatform("windows")]
    public void Конкуренция_за_устройством_опознаётся_по_коду_ошибки()
    {
        Assert.True(MediaFoundationCamera.IsContention(unchecked((int)0xC00D36B5)));
        Assert.True(MediaFoundationCamera.IsContention(unchecked((int)0xC00D3EA3)));
        Assert.True(MediaFoundationCamera.IsContention(unchecked((int)0x80070020)));
        Assert.True(MediaFoundationCamera.IsContention(unchecked((int)0x800700AA)));

        // Отказ системы и прочие ошибки повторять нельзя.
        Assert.False(MediaFoundationCamera.IsContention(unchecked((int)0x80070005)));
        Assert.False(MediaFoundationCamera.IsContention(unchecked((int)0xC00D36B4)));
        Assert.False(MediaFoundationCamera.IsContention(0));
    }

    /// <summary>Ждёт завершения фонового перечисления камер.</summary>
    [SupportedOSPlatform("windows")]
    private static void WaitForEnumeration(DesktopCameraCapture capture, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow.Add(timeout);

        while (!capture.IsReady && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(100);
        }
    }
}
