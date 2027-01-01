using Roy.Application.UseCases;
using Roy.Core.Media;
using Roy.Core.Protocol;
using Roy.Infrastructure.Crypto;
using Roy.Infrastructure.Media;
using Roy.Infrastructure.Security;
using Roy.Infrastructure.Storage;
using Roy.Infrastructure.Time;
using SkiaSharp;

namespace Roy.Core.Tests;

/// <summary>
/// Медиаредактор (§5.8, ME-01…ME-05, AC-21): кадрирование, поворот и масштаб
/// применяются к исходнику до конвертации, поэтому в ленту попадает именно
/// то изображение, которое собрал пользователь.
/// </summary>
public sealed class MediaEditorTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "editor-" + Guid.NewGuid().ToString("N"));

    private LiteDbLocalStore? _store;

    public void Dispose()
    {
        _store?.Dispose();

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void Кадрирование_оставляет_только_выбранную_часть()
    {
        var editor = new SkiaPhotoEditor();
        var source = BuildSourceImage();

        var edited = editor.Apply(source, new MediaEdit(0, 1.0, 0, 0, 0.5, 0.5));
        Assert.NotNull(edited);

        var bitmap = SKBitmap.Decode(edited!);
        Assert.NotNull(bitmap);
        Assert.Equal(50, bitmap!.Width);
        Assert.Equal(50, bitmap.Height);

        // Верхняя левая четверть исходника — красная.
        var pixel = bitmap.GetPixel(10, 10);
        Assert.True(pixel.Red > 200 && pixel.Green < 60 && pixel.Blue < 60, "Кадр взят не из той части исходника.");
    }

    [Fact]
    public void Поворот_и_масштаб_меняют_размер_кадра()
    {
        var editor = new SkiaPhotoEditor();
        var source = BuildSourceImage();

        // Половина по ширине: 100×50.
        var cropped = editor.Apply(source, new MediaEdit(0, 1.0, 0, 0, 1.0, 0.5));
        Assert.NotNull(cropped);

        var bitmap = SKBitmap.Decode(cropped!);
        Assert.NotNull(bitmap);
        Assert.Equal(100, bitmap!.Width);
        Assert.Equal(50, bitmap.Height);

        // Поворот на 90° меняет стороны местами, масштаб увеличивает вдвое.
        var turned = editor.Apply(source, new MediaEdit(90, 2.0, 0, 0, 1.0, 0.5));
        Assert.NotNull(turned);

        var turnedBitmap = SKBitmap.Decode(turned!);
        Assert.NotNull(turnedBitmap);
        Assert.Equal(100, turnedBitmap!.Width);
        Assert.Equal(200, turnedBitmap.Height);
    }

    [Fact]
    public void Пустая_правка_оставляет_исходник_без_изменений()
    {
        var editor = new SkiaPhotoEditor();
        var source = BuildSourceImage();

        var edited = editor.Apply(source, MediaEdit.None);
        Assert.NotNull(edited);

        var bitmap = SKBitmap.Decode(edited!);
        Assert.NotNull(bitmap);
        Assert.Equal(100, bitmap!.Width);
        Assert.Equal(100, bitmap.Height);
    }

    [Fact]
    public async Task Публикация_с_правкой_публикует_отредактированное_фото()
    {
        var ct = TestContext.Current.CancellationToken;
        var signer = new SodiumEd25519Signer();
        var clock = new SystemClock();

        var store = new LiteDbLocalStore(Path.Combine(_root, "roy.db"));
        _store = store;

        var vault = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), store);
        await new BootstrapIdentity(vault, store, signer, clock).RunAsync(ct);

        var publish = new PublishMediaPost(store, vault, signer, clock, new SkiaMediaPipeline(), null, new SkiaPhotoEditor());
        var source = BuildSourceImage();

        var plain = await publish.RunAsync("Новость с фото", [source], ct);
        Assert.True(plain.Published, plain.Error);
        Assert.Equal(100, plain.Attachments![0].Width);
        Assert.Equal(100, plain.Attachments[0].Height);

        // Тот же исходник, но с кадрированием: в ленту идёт кадр 50×50.
        var edited = await publish.RunAsync(
            "Новость с отредактированным фото",
            [new MediaSource(source, new MediaEdit(0, 1.0, 0, 0, 0.5, 0.5))],
            ct);

        Assert.True(edited.Published, edited.Error);
        Assert.Equal(50, edited.Attachments![0].Width);
        Assert.Equal(50, edited.Attachments[0].Height);
        Assert.NotEqual(plain.Attachments[0].Size, edited.Attachments[0].Size);

        // Правка попадает в подписанное событие: файл в ленте — уже отредактированный.
        var feed = await new ReadFeed(store).RunAsync(null, ct);
        var post = feed.FirstOrDefault(item => item.Text == "Новость с отредактированным фото");
        Assert.NotNull(post);
        Assert.NotNull(post!.Media);
        Assert.Equal(50, post!.Media![0].Width);
    }

    /// <summary>Исходник 100×100: четыре цветных квадранта.</summary>
    private static byte[] BuildSourceImage()
    {
        using var bitmap = new SKBitmap(100, 100, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bitmap);

        canvas.Clear(new SKColor(255, 255, 255, 255));
        canvas.DrawRect(new SKRect(0, 0, 50, 50), new SKPaint { Color = new SKColor(220, 30, 30) });
        canvas.DrawRect(new SKRect(50, 0, 100, 50), new SKPaint { Color = new SKColor(30, 200, 60) });
        canvas.DrawRect(new SKRect(0, 50, 50, 100), new SKPaint { Color = new SKColor(40, 80, 220) });

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
