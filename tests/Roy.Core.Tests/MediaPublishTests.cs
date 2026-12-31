using System.Text.Json.Nodes;
using Roy.Application.UseCases;
using Roy.Core.Limits;
using Roy.Core.Protocol;
using Roy.Infrastructure.Media;
using SkiaSharp;

namespace Roy.Core.Tests;

/// <summary>
/// Публикация новости с фото (§5.7–§5.8): проверка, конвертация, хеши, торрент v2
/// и подписанное событие с превью и описанием раздачи.
/// </summary>
public sealed class MediaPublishTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "media-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Пост_с_фото_содержит_медиаинфо_и_превью()
    {
        var ct = TestContext.Current.CancellationToken;
        using var node = new TestNode(_root, "node");
        await node.Bootstrap.RunAsync(ct);

        var publish = new PublishMediaPost(node.Store, node.Vault, node.Signer, node.Clock, new SkiaMediaPipeline());
        var result = await publish.RunAsync("Новость с фотографией", [CreatePng(1200, 900)], ct);

        Assert.True(result.Published, result.Error);
        var evt = result.Event!;
        Assert.Equal(EventTypes.PostCreate, evt.Type);

        var media = evt.Payload["media"]!.AsArray();
        Assert.Single(media);

        var item = media[0]!.AsObject();
        Assert.Equal("photo", item["kind"]!.GetValue<string>());
        Assert.Equal("image/webp", item["mime"]!.GetValue<string>());
        Assert.False(string.IsNullOrEmpty(item["sha256"]!.GetValue<string>()));
        Assert.False(string.IsNullOrEmpty(item["preview"]!.GetValue<string>()));

        // Описание раздачи: infohash и корневые хеши кусков (BEP 52).
        var metainfo = item["metainfo"]!.AsObject();
        Assert.False(string.IsNullOrEmpty(metainfo["infohash"]!.GetValue<string>()));

        var files = metainfo["files"]!.AsArray();
        Assert.Single(files);
        var file = files[0]!.AsObject();
        Assert.Equal("photo-1.webp", file["name"]!.GetValue<string>());
        Assert.False(string.IsNullOrEmpty(file["piecesRoot"]!.GetValue<string>()));

        // Событие укладывается в лимит §4.4.
        Assert.True(evt.SignedBytes.Length <= ProtocolLimits.MaxSignedEventBytes);
    }

    [Fact]
    public async Task Нечитаемый_файл_не_публикуется()
    {
        var ct = TestContext.Current.CancellationToken;
        using var node = new TestNode(_root, "node");
        await node.Bootstrap.RunAsync(ct);

        var publish = new PublishMediaPost(node.Store, node.Vault, node.Signer, node.Clock, new SkiaMediaPipeline());
        var result = await publish.RunAsync("Новость с битым файлом", [new byte[] { 1, 2, 3, 4 }], ct);

        Assert.False(result.Published);
        Assert.Contains("не декодируется", result.Error!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Пустой_текст_не_публикуется()
    {
        var ct = TestContext.Current.CancellationToken;
        using var node = new TestNode(_root, "node");
        await node.Bootstrap.RunAsync(ct);

        var publish = new PublishMediaPost(node.Store, node.Vault, node.Signer, node.Clock, new SkiaMediaPipeline());
        var result = await publish.RunAsync("   ", [CreatePng(64, 64)], ct);

        Assert.False(result.Published);
        Assert.Contains("Пустая публикация", result.Error!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Больше_пяти_фото_не_публикуется()
    {
        var ct = TestContext.Current.CancellationToken;
        using var node = new TestNode(_root, "node");
        await node.Bootstrap.RunAsync(ct);

        var photos = Enumerable.Range(0, 6).Select(_ => CreatePng(64, 64)).ToArray();
        var publish = new PublishMediaPost(node.Store, node.Vault, node.Signer, node.Clock, new SkiaMediaPipeline());
        var result = await publish.RunAsync("Слишком много фото", photos, ct);

        Assert.False(result.Published);
        Assert.Contains("фото", result.Error!, StringComparison.Ordinal);
    }

    private static byte[] CreatePng(int width, int height)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(60, 110, 90));
            using var paint = new SKPaint { Color = new SKColor(240, 200, 90) };
            canvas.DrawCircle(width / 2f, height / 2f, Math.Min(width, height) / 4f, paint);
        }

        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 95);
        return data.ToArray();
    }
}
