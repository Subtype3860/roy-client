using Roy.Core.Camera;

namespace Roy.Core.Tests;

/// <summary>
/// Общие правила камеры (§4.2, §4.3, §5.10): захват экрана камерой не считается,
/// кадр поворачивается одинаково на всех платформах.
/// </summary>
public sealed class CameraPolicyTests
{
    [Fact]
    public void Захват_экрана_не_считается_камерой()
    {
        Assert.True(CameraPolicy.IsScreenCaptureDevice("Microsoft WDM Image Capture"));
        Assert.True(CameraPolicy.IsScreenCaptureDevice("OBS Virtual Camera"));
        Assert.True(CameraPolicy.IsScreenCaptureDevice("Захват экрана"));
        Assert.False(CameraPolicy.IsScreenCaptureDevice("HD Webcam C920"));
        Assert.False(CameraPolicy.IsScreenCaptureDevice(string.Empty));
        Assert.False(CameraPolicy.IsScreenCaptureDevice(null));
    }

    [Fact]
    public void Выбирается_первая_настоящая_камера()
    {
        var devices = new[] { "Microsoft WDM Image Capture", "HD Webcam C920", "USB Camera" };

        Assert.Equal("HD Webcam C920", CameraPolicy.SelectDevice(devices));
        Assert.Equal(string.Empty, CameraPolicy.SelectDevice(Array.Empty<string>()));
    }

    [Fact]
    public void Камера_по_индексу_не_берёт_захват_экрана()
    {
        var devices = new[] { "Microsoft WDM Image Capture", "HD Webcam C920" };

        Assert.Equal(string.Empty, CameraPolicy.SelectDevice(devices, 0));
        Assert.Equal("HD Webcam C920", CameraPolicy.SelectDevice(devices, 1));
        Assert.Equal(string.Empty, CameraPolicy.SelectDevice(devices, 5));
        Assert.Equal(string.Empty, CameraPolicy.SelectDevice(devices, -1));
    }

    [Fact]
    public void Поворот_кадра_меняет_места_пиксели()
    {
        // Кадр 2×2: A красный, B зелёный, C синий, D белый.
        var frame = new byte[]
        {
            0, 0, 255, 255,
            0, 255, 0, 255,
            255, 0, 0, 255,
            255, 255, 255, 255,
        };

        var rotated = CameraPolicy.RotateBgra(frame, 2, 2);

        // После поворота по часовой стрелке: C A / D B.
        Assert.Equal(255, rotated[0]);
        Assert.Equal(0, rotated[2]);
        Assert.Equal(0, rotated[4]);
        Assert.Equal(255, rotated[6]);
        Assert.Equal(255, rotated[8]);
        Assert.Equal(0, rotated[12]);
        Assert.Equal(255, rotated[13]);
    }

    [Fact]
    public void Поворот_узкого_кадра_меняет_стороны()
    {
        // Кадр 2×1: слева красный, справа синий.
        var frame = new byte[]
        {
            0, 0, 255, 255,
            255, 0, 0, 255,
        };

        var rotated = CameraPolicy.RotateBgra(frame, 2, 1);

        // После поворота кадр 1×2: сверху красный (слева был), снизу синий.
        Assert.Equal(255, rotated[2]);
        Assert.Equal(0, rotated[6]);
        Assert.Equal(255, rotated[4]);
    }

    [Fact]
    public void Поворот_не_меняет_кадр_неверного_размера()
    {
        var frame = new byte[] { 1, 2, 3, 4 };

        var rotated = CameraPolicy.RotateBgra(frame, 4, 4);

        Assert.Equal(frame, rotated);
    }
}
