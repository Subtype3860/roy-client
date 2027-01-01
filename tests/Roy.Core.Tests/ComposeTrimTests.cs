using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Media;
using Roy.Core.Spelling;
using Roy.Infrastructure.Crypto;
using Roy.Infrastructure.Media;
using Roy.Infrastructure.Security;
using Roy.Infrastructure.Storage;
using Roy.Infrastructure.Time;
using Roy.Ui.ViewModels;

namespace Roy.Core.Tests;

/// <summary>
/// Публикация новости с роликом (MD-17, AC-20, AC-21): ролик длиннее трёх минут
/// публикуется только после явного выбора пользователя, а правка кадра доходит
/// до конвейера вместе с обрезкой по времени.
/// </summary>
public sealed class ComposeTrimTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "compose-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
                // Файл может быть ещё открыт: временный каталог теста не мешает.
            }
        }
    }

    [Fact]
    public async Task Ролик_длиннее_трёх_минут_требует_выбора_перед_публикацией()
    {
        var ct = TestContext.Current.CancellationToken;
        var pipeline = new FakeVideoPipeline();
        var compose = await CreateComposeAsync(pipeline, ct);

        var published = 0;
        compose = await CreateComposeAsync(pipeline, ct, () => published++);
        compose.Text = "Новость с роликом";

        // Ролик длиннее трёх минут: публикация не идёт, пока пользователь не выбрал.
        compose.Attachments.Add(new AttachmentItem
        {
            Id = "video-1",
            Name = "ролик.webm",
            Content = DemoVideoFactory.CreateSampleWebm(160, 90, 2),
            IsVideo = true,
            Duration = 220,
            TrimEnd = 220,
        });

        compose.PublishCommand.Execute(null);

        Assert.True(compose.ShowTrimConfirm);
        Assert.Equal(0, published);
        Assert.Contains("минут", compose.TrimConfirmText, StringComparison.OrdinalIgnoreCase);

        // Отмена: выбор закрывается, публикации не было.
        compose.CancelTrimCommand.Execute(null);

        Assert.False(compose.ShowTrimConfirm);
        Assert.Equal(0, published);
    }

    [Fact]
    public async Task Обрезка_до_трёх_минут_публикует_ролик_и_доносит_правку_кадра()
    {
        var ct = TestContext.Current.CancellationToken;
        var pipeline = new FakeVideoPipeline();
        var published = 0;
        var compose = await CreateComposeAsync(pipeline, ct, () => published++);
        compose.Text = "Новость с роликом";

        compose.Attachments.Add(new AttachmentItem
        {
            Id = "video-1",
            Name = "ролик.webm",
            Content = DemoVideoFactory.CreateSampleWebm(160, 90, 2),
            IsVideo = true,
            Duration = 220,
            TrimEnd = 220,
            Rotation = 90,
            CropLeft = 0.25,
            CropRight = 0.75,
        });

        compose.PublishCommand.Execute(null);
        Assert.True(compose.ShowTrimConfirm);

        compose.TrimAndPublishCommand.Execute(null);
        await WaitAsync(() => published == 1, ct);

        Assert.False(compose.ShowTrimConfirm);
        Assert.Equal(1, published);

        // Ролик обрезан до трёх минут, а правка кадра дошла до конвейера (ME-01…ME-05).
        Assert.NotNull(pipeline.LastTimeEdit);
        Assert.Equal(0, pipeline.LastTimeEdit!.StartMs);
        Assert.Equal(180_000, pipeline.LastTimeEdit.EndMs);

        Assert.NotNull(pipeline.LastFrameEdit);
        Assert.Equal(90, pipeline.LastFrameEdit!.Rotation);
        Assert.Equal(0.25, pipeline.LastFrameEdit.CropLeft, 3);
        Assert.Equal(0.75, pipeline.LastFrameEdit.CropRight, 3);
    }

    /// <summary>Ожидание состояния: команда выполняется в фоне.</summary>
    private static async Task WaitAsync(Func<bool> condition, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);

        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(25, ct);
        }

        Assert.Fail("Ожидаемое состояние не наступило за отведённое время.");
    }

    private async Task<ComposeViewModel> CreateComposeAsync(
        FakeVideoPipeline pipeline,
        CancellationToken ct,
        Action? onPublished = null)
    {
        var store = new LiteDbLocalStore(Path.Combine(_root, Guid.NewGuid().ToString("N") + ".db"));
        var signer = new SodiumEd25519Signer();
        var clock = new SystemClock();
        var vault = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), store);

        await new BootstrapIdentity(vault, store, signer, clock).RunAsync(ct);

        var publishMedia = new PublishMediaPost(
            store,
            vault,
            signer,
            clock,
            new SkiaMediaPipeline(),
            exchange: null,
            editor: null,
            video: pipeline);

        return new ComposeViewModel(
            new PublishTextPost(store, vault, signer, clock),
            new QuietSpellChecker(),
            onPublished is null ? null : () => { onPublished(); return Task.CompletedTask; },
            publishMedia: publishMedia);
    }

    /// <summary>Конвейер видео с фиксированным результатом: проверяем правки, а не кодирование.</summary>
    private sealed class FakeVideoPipeline : IVideoPipeline
    {
        public VideoEdit? LastTimeEdit { get; private set; }

        public MediaEdit? LastFrameEdit { get; private set; }

        public VideoConversionResult ConvertVideo(byte[] source, VideoEdit? edit = null, MediaEdit? frameEdit = null)
        {
            LastTimeEdit = edit;
            LastFrameEdit = frameEdit;

            return new VideoConversionResult(
                true,
                null,
                DemoVideoFactory.CreateSampleWebm(160, 90, 2),
                160,
                90,
                1000,
                false);
        }
    }

    /// <summary>Проверка орфографии без словаря: редактору новости она не нужна.</summary>
    private sealed class QuietSpellChecker : ISpellChecker
    {
        public bool IsAvailable => false;

        public Task<IReadOnlyList<SpellIssue>> CheckAsync(string text, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SpellIssue>>([]);

        public Task<IReadOnlyList<string>> SuggestAsync(string word, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>([]);
    }
}
