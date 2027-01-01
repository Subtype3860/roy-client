using Roy.Core.Media;

namespace Roy.Core.Tests;

/// <summary>
/// Правка кадра видео (ME-01…ME-05): кадрирование и поворот. Правила живут в ядре,
/// поэтому одинаковы для всех платформ и проверяются обычными тестами.
/// </summary>
public sealed class FrameTransformTests
{
    /// <summary>Кадр 4×2: каждый пиксель — свой цвет.</summary>
    private static byte[] Frame()
    {
        var pixels = new byte[]
        {
            1, 0, 0, 255, 2, 0, 0, 255, 3, 0, 0, 255, 4, 0, 0, 255,
            5, 0, 0, 255, 6, 0, 0, 255, 7, 0, 0, 255, 8, 0, 0, 255,
        };

        return pixels;
    }

    private static int Pixel(byte[] bgra, int width, int x, int y)
        => bgra[(y * width + x) * 4];

    [Fact]
    public void Правка_без_изменений_оставляет_кадр_как_есть()
    {
        var source = Frame();

        var (bgra, width, height) = FrameTransform.Apply(source, 4, 2, MediaEdit.None);

        Assert.Equal(4, width);
        Assert.Equal(2, height);
        Assert.Equal(source, bgra);
    }

    [Fact]
    public void Кадрирование_оставляет_только_выбранную_область()
    {
        // Оставляем вторую и третью колонки из четырёх.
        var edit = new MediaEdit(0, 1.0, 0.25, 0.0, 0.75, 1.0);

        var (bgra, width, height) = FrameTransform.Apply(Frame(), 4, 2, edit);

        Assert.Equal(2, width);
        Assert.Equal(2, height);
        Assert.Equal(2, Pixel(bgra, width, 0, 0));
        Assert.Equal(3, Pixel(bgra, width, 1, 0));
        Assert.Equal(6, Pixel(bgra, width, 0, 1));
        Assert.Equal(7, Pixel(bgra, width, 1, 1));
    }

    [Fact]
    public void Кадрирование_не_выходит_за_исходник()
    {
        var edit = new MediaEdit(0, 1.0, -0.5, 0.0, 2.0, 1.0);

        var (bgra, width, height) = FrameTransform.Apply(Frame(), 4, 2, edit);

        Assert.Equal(4, width);
        Assert.Equal(2, height);
        Assert.Equal(1, Pixel(bgra, width, 0, 0));
    }

    [Fact]
    public void Поворот_на_90_меняет_стороны_местами_и_крутит_по_часовой()
    {
        var (bgra, width, height) = FrameTransform.Apply(Frame(), 4, 2, new MediaEdit(90, 1.0, 0, 0, 1, 1));

        Assert.Equal(2, width);
        Assert.Equal(4, height);

        // Поворот по часовой стрелке: верхняя строка исходника уходит в правый столбец.
        Assert.Equal(1, Pixel(bgra, width, 1, 0));
        Assert.Equal(5, Pixel(bgra, width, 0, 0));
        Assert.Equal(2, Pixel(bgra, width, 1, 1));
        Assert.Equal(6, Pixel(bgra, width, 0, 1));
    }

    [Fact]
    public void Поворот_на_180_переворачивает_кадр()
    {
        var (bgra, width, height) = FrameTransform.Apply(Frame(), 4, 2, new MediaEdit(180, 1.0, 0, 0, 1, 1));

        Assert.Equal(4, width);
        Assert.Equal(2, height);
        Assert.Equal(8, Pixel(bgra, width, 0, 0));
        Assert.Equal(5, Pixel(bgra, width, 3, 0));
    }

    [Fact]
    public void Поворот_на_270_крутит_против_часовой()
    {
        var (bgra, width, height) = FrameTransform.Apply(Frame(), 4, 2, new MediaEdit(270, 1.0, 0, 0, 1, 1));

        Assert.Equal(2, width);
        Assert.Equal(4, height);

        // Левый верхний угол исходника уходит в левый нижний угол повёрнутого кадра.
        Assert.Equal(1, Pixel(bgra, width, 0, 3));
        Assert.Equal(2, Pixel(bgra, width, 0, 2));
    }

    [Fact]
    public void Размер_после_правки_совпадает_с_применённым_кадром()
    {
        var edit = new MediaEdit(90, 1.0, 0.25, 0.0, 0.75, 1.0);

        var (measuredWidth, measuredHeight) = FrameTransform.Measure(4, 2, edit);
        var (bgra, width, height) = FrameTransform.Apply(Frame(), 4, 2, edit);

        Assert.Equal(measuredWidth, width);
        Assert.Equal(measuredHeight, height);
        Assert.Equal(2, width);
        Assert.Equal(2, height);
    }

    [Fact]
    public void Поворот_на_не_кратный_90_считается_поворотом_на_ноль()
    {
        var edit = new MediaEdit(45, 1.0, 0, 0, 1, 1).Normalize();

        Assert.Equal(0, edit.Rotation);
    }
}
