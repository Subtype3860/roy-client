using System.Security.Cryptography;
using Roy.Application.UseCases;
using Roy.Core.Media;
using Roy.Core.Protocol;
using Roy.Infrastructure.Crypto;
using Roy.Infrastructure.Media;
using Roy.Infrastructure.Security;
using Roy.Infrastructure.Storage;
using Roy.Infrastructure.Time;
using Roy.Ui.ViewModels;
using SkiaSharp;

namespace Roy.Core.Tests;

/// <summary>
/// Сценарии медиаредактора (ME-08, AC-21): «Сброс» возвращает исходный кадр,
/// отмена спрашивает подтверждения и ничего не применяет, а исходный файл на
/// диске при публикации не меняется.
/// </summary>
public sealed class MediaEditorFlowTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "editorflow-" + Guid.NewGuid().ToString("N"));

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
    public void Сброс_возвращает_исходный_кадр()
    {
        var editor = new MediaEditorViewModel();
        var attachment = new AttachmentItem
        {
            Id = "photo-1",
            Name = "photo.png",
            Rotation = 90,
            Scale = 1.5,
            CropLeft = 0.25,
            CropRight = 0.75,
            Duration = 12,
        };

        editor.Load(attachment);

        // Пользователь правит кадр дальше.
        editor.RotateRightCommand.Execute(null);
        editor.ZoomInCommand.Execute(null);
        editor.CropLeftByCommand.Execute(null);
        Assert.True(editor.HasChanges);

        editor.ResetCommand.Execute(null);

        // Возврат именно к тому кадру, с которым редактор открыли.
        Assert.Equal(90, editor.Rotation);
        Assert.Equal(1.5, editor.Scale);
        Assert.Equal(0.25, editor.CropLeft);
        Assert.Equal(0.75, editor.CropRight);
        Assert.False(editor.HasChanges);
    }

    [Fact]
    public void Отмена_с_правкой_спрашивает_подтверждения()
    {
        var editor = new MediaEditorViewModel();
        var cancelled = false;
        editor.OnCancel = () => cancelled = true;

        var attachment = new AttachmentItem { Id = "photo-1", Name = "photo.png" };
        editor.Load(attachment);

        // Без правок редактор закрывается сразу.
        editor.RequestCancelCommand.Execute(null);
        Assert.False(editor.ShowCancelConfirm);
        Assert.True(cancelled);

        // С правками сначала вопрос: «Отменить изменения?».
        cancelled = false;
        editor.RotateRightCommand.Execute(null);
        editor.RequestCancelCommand.Execute(null);
        Assert.True(editor.ShowCancelConfirm);
        Assert.False(cancelled);

        // «Нет, продолжить» — правки остаются, редактор открыт.
        editor.KeepEditingCommand.Execute(null);
        Assert.False(editor.ShowCancelConfirm);
        Assert.False(cancelled);
        Assert.Equal(90, editor.Rotation);

        // «Да, отменить» — редактор закрывается, правка на вложение не попала.
        editor.RequestCancelCommand.Execute(null);
        editor.ConfirmCancelCommand.Execute(null);
        Assert.True(cancelled);
        Assert.Equal(0, attachment.Rotation);
    }

    [Fact]
    public void Применение_переносит_правку_на_вложение()
    {
        var editor = new MediaEditorViewModel();
        var attachment = new AttachmentItem { Id = "photo-1", Name = "photo.png" };
        editor.Load(attachment);

        editor.RotateRightCommand.Execute(null);
        editor.CropLeft = 0.2;
        editor.CropRight = 0.8;
        editor.CropLeftByCommand.Execute(null);
        editor.ApplyCommand.Execute(null);

        Assert.Equal(90, attachment.Rotation);
        Assert.Equal(0.15, attachment.CropLeft, 3);
        Assert.Equal(0.75, attachment.CropRight, 3);
        Assert.False(editor.HasChanges);
    }

    [Fact]
    public async Task Исходный_файл_на_диске_не_меняется_при_публикации_с_правкой()
    {
        var ct = TestContext.Current.CancellationToken;
        var signer = new SodiumEd25519Signer();
        var clock = new SystemClock();

        Directory.CreateDirectory(_root);

        var store = new LiteDbLocalStore(Path.Combine(_root, "roy.db"));
        _store = store;

        var vault = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), store);
        await new BootstrapIdentity(vault, store, signer, clock).RunAsync(ct);

        var publish = new PublishMediaPost(store, vault, signer, clock, new SkiaMediaPipeline(), null, new SkiaPhotoEditor());
        var source = BuildSourceImage();
        var path = Path.Combine(_root, "source.png");

        await File.WriteAllBytesAsync(path, source, ct);
        var before = await HashAsync(path, ct);

        var published = await publish.RunAsync(
            "Новость с отредактированным фото",
            [new MediaSource(source, new MediaEdit(0, 1.0, 0, 0, 0.5, 0.5))],
            ct);

        Assert.True(published.Published, published.Error);
        Assert.Equal(50, published.Attachments![0].Width);

        // Исходник на диске остался тем же: правка сделана в памяти.
        Assert.Equal(before, await HashAsync(path, ct));
    }

    /// <summary>Хеш файла: исходник должен остаться нетронутым.</summary>
    private static async Task<string> HashAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash);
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
