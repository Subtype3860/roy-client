using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Roy.Application.Abstractions;
using Roy.Application.Feed;
using Roy.Application.UseCases;
using Roy.Core.Identity;
using Roy.Core.Messages;
using Roy.Core.Media;
using Roy.Core.Protocol;
using Roy.Infrastructure.Crypto;
using Roy.Infrastructure.Media;
using Roy.Infrastructure.Security;
using Roy.Infrastructure.Spelling;
using Roy.Infrastructure.Storage;
using Roy.Infrastructure.Time;
using Roy.Platform.Desktop;
using Roy.Ui.ViewModels;

namespace Roy.Desktop;

/// <summary>
/// Стенд замеров интерфейса (§10.1, AC-15): кэшированная лента, локальное
/// сохранение публикации, проверка орфографии, отклик перемотки и память
/// при больших списках. Отчёт пишется в JSON: по нему видно, что измерено
/// на этой машине, а что требует другого эталона.
/// </summary>
internal static class UiBenchHost
{
    /// <summary>Число слов в проверяемом тексте.</summary>
    private const int SpellWords = 1000;

    /// <summary>Число диалогов в проверке памяти.</summary>
    private const int Dialogs = 100;

    public static async Task<int> RunAsync(BenchOptions options, CancellationToken cancellationToken = default)
    {
        var watch = Stopwatch.StartNew();
        var root = Path.Combine(options.Artifacts, "ui-data");

        // Данные прошлого прогона стираются: иначе лента измеряется по кэшу.
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }

        Directory.CreateDirectory(root);

        var report = new UiBenchReport
        {
            StartedAt = DateTimeOffset.UtcNow,
            Machine = Environment.MachineName,
            Os = Environment.OSVersion.VersionString,
            Processor = Environment.ProcessorCount,
            Runtime = Environment.Version.ToString(),
            Posts = options.Posts,
        };

        using var store = new LiteDbLocalStore(Path.Combine(root, "roy.db"));
        var secrets = DesktopSecretStore.Create(Path.Combine(root, "secrets"));
        var vault = new SodiumIdentityVault(new SodiumKeyGenerator(), secrets, store);
        var signer = new SodiumEd25519Signer();
        var clock = new SystemClock();

        var bootstrap = await new BootstrapIdentity(vault, store, signer, clock)
            .RunAsync(cancellationToken)
            .ConfigureAwait(false);

        var identity = bootstrap.Identity;

        // Наполнение базы: посты, комментарии и диалоги (§10.1: 1000 постов,
        // 1000 комментариев, 100 диалогов).
        var setup = Stopwatch.StartNew();
        var postIds = await CreatePostsAsync(store, signer, identity, bootstrap.Manifest, options.Posts, cancellationToken)
            .ConfigureAwait(false);
        await CreateCommentsAsync(store, signer, identity, bootstrap.Manifest, postIds, cancellationToken)
            .ConfigureAwait(false);
        await CreateDialogsAsync(store, clock, Dialogs, cancellationToken).ConfigureAwait(false);
        setup.Stop();
        report.SetupMs = setup.ElapsedMilliseconds;

        // 1. Кэшированная лента: первая страница постов (§10.1: ≤ 700 мс).
        var feedWatch = Stopwatch.StartNew();
        var feed = new FeedViewModel(new ReadFeed(store));
        await feed.RefreshAsync().ConfigureAwait(true);
        feedWatch.Stop();

        report.FeedLoadMs = feedWatch.ElapsedMilliseconds;
        report.FeedPageItems = feed.Items.Count;
        report.FeedHasMore = feed.HasMoreItems;

        // Догрузка остальных страниц: замеряется постраничная стоимость — она
        // идёт в обработчике прокрутки и не должна съедать кадр (60 fps).
        var pagesWatch = Stopwatch.StartNew();
        var viewPages = new List<long>();

        while (feed.HasMoreItems)
        {
            var pageWatch = Stopwatch.StartNew();
            await feed.LoadMoreCommand.ExecuteAsync(null).ConfigureAwait(true);
            pageWatch.Stop();
            viewPages.Add(pageWatch.ElapsedMilliseconds);
        }

        pagesWatch.Stop();
        report.FeedAllMs = pagesWatch.ElapsedMilliseconds;
        report.FeedViewPageMedianMs = Median(viewPages);
        report.FeedViewPageMaxMs = viewPages.Count > 0 ? viewPages.Max() : 0;
        report.FeedItems = feed.Items.Count;
        report.FeedPages = report.FeedPageItems > 0
            ? (int)Math.Ceiling(report.FeedItems / (double)report.FeedPageItems)
            : 0;
        report.FeedPageMs = report.FeedPages > 0 ? report.FeedAllMs / report.FeedPages : 0;

        // Стоимость страницы у хранилища: отдельно от вида. Так видно, что
        // именно стоит догрузка (FE-06).
        var reader = new ReadFeed(store);
        var storeCursor = FeedCursor.Empty;
        var storePages = new List<long>();
        var cardPages = new List<long>();
        var cards = new List<PostItem>();

        while (true)
        {
            var pageWatch = Stopwatch.StartNew();
            var page = await reader
                .RunPageAsync(null, storeCursor, 50, cancellationToken)
                .ConfigureAwait(false);
            pageWatch.Stop();

            storePages.Add(pageWatch.ElapsedMilliseconds);
            storeCursor = page.Cursor;

            // Карточки строятся в потоке интерфейса — это и есть работа,
            // которая должна уложиться в кадр прокрутки (§10.1).
            var cardWatch = Stopwatch.StartNew();
            foreach (var item in page.Items)
            {
                cards.Add(PostItem.From(item));
            }

            cardWatch.Stop();
            cardPages.Add(cardWatch.ElapsedMilliseconds);

            if (page.Items.Count < 50)
            {
                break;
            }
        }

        report.FeedStorePages = storePages.Count;
        report.FeedStorePageFirstMs = storePages.Count > 0 ? storePages[0] : 0;
        report.FeedStorePageMedianMs = Median(storePages);
        report.FeedStorePageLastMs = storePages.Count > 0 ? storePages[^1] : 0;
        report.FeedCardMedianMs = Median(cardPages);
        report.FeedCardMaxMs = cardPages.Count > 0 ? cardPages.Max() : 0;

        // Из чего складывается страница: выборка постов и счётчики комментариев.
        var queryWatch = Stopwatch.StartNew();
        var rows = await store
            .LoadPostEventsPageAsync(identity.ChannelId, null, 50, cancellationToken)
            .ConfigureAwait(false);
        queryWatch.Stop();
        report.FeedStoreQueryMs = queryWatch.ElapsedMilliseconds;

        var countWatch = Stopwatch.StartNew();
        foreach (var row in rows)
        {
            await store
                .CountCommentsAsync(identity.ChannelId, row.Event.Id, cancellationToken)
                .ConfigureAwait(false);
        }

        countWatch.Stop();
        report.FeedStoreCountsMs = countWatch.ElapsedMilliseconds;

        // Повторная сборка ленты — прогретый кэш: так она открывается при перезапуске.
        var warmWatch = Stopwatch.StartNew();
        var warm = new FeedViewModel(new ReadFeed(store));
        await warm.RefreshAsync().ConfigureAwait(true);
        warmWatch.Stop();
        report.FeedWarmLoadMs = warmWatch.ElapsedMilliseconds;

        // Те же страницы на прогретой базе: одиночный выброс на холодной
        // базе не должен решать исход.
        var warmPages = new List<long>();

        while (warm.HasMoreItems)
        {
            var pageWatch = Stopwatch.StartNew();
            await warm.LoadMoreCommand.ExecuteAsync(null).ConfigureAwait(true);
            pageWatch.Stop();
            warmPages.Add(pageWatch.ElapsedMilliseconds);
        }

        report.FeedWarmPageMedianMs = Median(warmPages);
        report.FeedWarmPageMaxMs = warmPages.Count > 0 ? warmPages.Max() : 0;

        // 2. Локальное сохранение публикации (§10.1: ≤ 300 мс).
        var publish = new PublishTextPost(store, vault, signer, clock);
        var publishWatch = Stopwatch.StartNew();
        var published = await publish.RunAsync("Новость для замера сохранения", cancellationToken)
            .ConfigureAwait(false);
        publishWatch.Stop();

        report.PublishSaveMs = publishWatch.ElapsedMilliseconds;
        report.PublishSaved = published is not null;

        // 3. Проверка орфографии (§10.1: до 150 мс на слово). Словарь
        // распаковывается в каталог стенда: системная временная папка может быть
        // недоступна для записи.
        var spellingDirectory = Path.Combine(root, "spelling");
        Directory.CreateDirectory(spellingDirectory);
        var checker = new HunspellSpellChecker(null, spellingDirectory);
        await checker.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
        report.SpellAvailable = checker.IsAvailable;

        if (checker.IsAvailable)
        {
            var text = BuildText(SpellWords);
            var spellWatch = Stopwatch.StartNew();
            var issues = await checker.CheckAsync(text, cancellationToken).ConfigureAwait(false);
            spellWatch.Stop();

            report.SpellCheckMs = spellWatch.ElapsedMilliseconds;
            report.SpellMsPerWord = spellWatch.Elapsed.TotalMilliseconds / SpellWords;
            report.SpellIssues = issues.Count;

            var suggestionWatch = Stopwatch.StartNew();
            var suggestions = await checker.SuggestAsync("Машыны", cancellationToken).ConfigureAwait(false);
            suggestionWatch.Stop();

            report.SpellSuggestionMs = suggestionWatch.ElapsedMilliseconds;
            report.SpellSuggestions = suggestions.Count;
        }

        // 4. Отклик перемотки (§10.1: ≤ 300 мс в пределах загруженного).
        var videoPath = Path.Combine(options.Artifacts, "seek.webm");
        if (!File.Exists(videoPath))
        {
            var sample = DemoVideoFactory.CreateSampleWebm(640, 360, 150, 30);
            await File.WriteAllBytesAsync(videoPath, sample, cancellationToken).ConfigureAwait(false);
        }

        var player = new WebmPlayer(new Vp9VideoDecoder(), clock, new OpusAudioDecoder(), null);
        using var source = new FileMediaPlaybackSource(videoPath, new FileInfo(videoPath).Length);
        var opened = await player.OpenAsync(source, verified: true, cancellationToken).ConfigureAwait(false);

        report.PlayerOpened = opened;

        if (opened)
        {
            player.Play();

            // Отклик перемотки: отклик до первого кадра после перемотки и
            // уточнение до точного кадра (PL-03, §10.1: ≤ 300 мс).
            var responses = new List<long>();
            var refinements = new List<long>();

            for (var attempt = 1; attempt <= 5; attempt++)
            {
                var target = player.DurationMs * attempt / 6;

                var seekWatch = Stopwatch.StartNew();
                player.Seek(target);
                await player.AdvanceAsync(cancellationToken).ConfigureAwait(false);
                seekWatch.Stop();
                responses.Add(seekWatch.ElapsedMilliseconds);

                var refineWatch = Stopwatch.StartNew();
                await player.AdvanceAsync(cancellationToken).ConfigureAwait(false);
                refineWatch.Stop();
                refinements.Add(refineWatch.ElapsedMilliseconds);

                report.SeekTargetMs = target;
                report.SeekPositionMs = player.PositionMs;
            }

            report.SeekFrameReady = player.CurrentFrame is not null;
            report.SeekResponseMs = Median(responses);
            report.SeekResponseMaxMs = responses.Max();
            report.SeekRefineMs = Median(refinements);

            player.Close();
        }

        // 5. Память при больших списках (§10.1: без OOM и утечек).
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        report.ManagedMb = GC.GetTotalMemory(false) / (1024d * 1024d);
        report.WorkingSetMb = Environment.WorkingSet / (1024d * 1024d);

        // Кадр прокрутки — 16 мс: в потоке интерфейса за страницу строится
        // только карточки, выборка из базы идёт в фоне (§10.1, FE-06).
        report.Ok = report.FeedLoadMs <= 700
            && report.FeedWarmLoadMs <= 700
            && report.FeedCardMedianMs <= 16
            && report.PublishSaveMs <= 300
            && report.SpellAvailable
            && report.SpellMsPerWord <= 150
            && report.SeekResponseMs <= 300
            && report.FeedItems == options.Posts;

        report.FinishedAt = DateTimeOffset.UtcNow;
        report.ElapsedMs = watch.ElapsedMilliseconds;

        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(
            Path.Combine(options.Artifacts, "bench-ui.json"),
            json,
            cancellationToken).ConfigureAwait(false);

        Console.WriteLine(json);
        return report.Ok ? 0 : 1;
    }

    /// <summary>Посты канала: подписанные события типа post.create.</summary>
    private static async Task<IReadOnlyList<string>> CreatePostsAsync(
        LiteDbLocalStore store,
        SodiumEd25519Signer signer,
        Identity identity,
        ChannelManifest manifest,
        int count,
        CancellationToken cancellationToken)
    {
        var postIds = new List<string>(count);

        for (var index = 0; index < count; index++)
        {
            var evt = new ChannelEvent
            {
                Type = EventTypes.PostCreate,
                Channel = identity.ChannelId,
                Author = identity.Fingerprint,
                Epoch = manifest.Epoch,
                Lamport = index + 1,

                // Новость ссылается на предыдущую: журнал остаётся связным и
                // число голов канала не растёт (§5.11).
                Parents = postIds.Count > 0 ? [postIds[^1]] : [],
                CreatedAt = DateTimeOffset.UtcNow.AddSeconds(-index),
                Body = new JsonObject
                {
                    ["text"] = $"Новость номер {index} для замера ленты",
                    ["allowComments"] = true,
                },
            };

            var signed = EventSigning.Sign(
                evt,
                signer,
                identity.Keys.Ed25519SecretKey,
                identity.Keys.Ed25519PublicKey);

            await store.SaveEventAsync(signed, evt.CreatedAt, cancellationToken).ConfigureAwait(false);
            postIds.Add(signed.Id);
        }

        return postIds;
    }

    /// <summary>Комментарии к постам: подписанные события типа post.comment.</summary>
    private static async Task CreateCommentsAsync(
        LiteDbLocalStore store,
        SodiumEd25519Signer signer,
        Identity identity,
        ChannelManifest manifest,
        IReadOnlyList<string> postIds,
        CancellationToken cancellationToken)
    {
        for (var index = 0; index < postIds.Count; index++)
        {
            var evt = new ChannelEvent
            {
                Type = EventTypes.PostComment,
                Channel = identity.ChannelId,
                Author = identity.Fingerprint,
                Epoch = manifest.Epoch,
                Lamport = postIds.Count + index + 1,

                // Комментарий отвечает на новость: она становится родителем.
                Parents = [postIds[index]],
                CreatedAt = DateTimeOffset.UtcNow.AddSeconds(-index),
                Body = new JsonObject
                {
                    ["postId"] = postIds[index],
                    ["text"] = $"Комментарий номер {index}",
                },
            };

            var signed = EventSigning.Sign(
                evt,
                signer,
                identity.Keys.Ed25519SecretKey,
                identity.Keys.Ed25519PublicKey);

            await store.SaveEventAsync(signed, evt.CreatedAt, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Диалоги: локальная история личных сообщений (§10.1: 100 диалогов).</summary>
    private static async Task CreateDialogsAsync(
        LiteDbLocalStore store,
        IClock clock,
        int count,
        CancellationToken cancellationToken)
    {
        for (var index = 0; index < count; index++)
        {
            var peer = new string('a', 8) + index.ToString("D4") + new string('b', 44);

            await store.SaveDirectMessageAsync(
                new DirectMessageRecord(
                    $"dm-{index}",
                    peer,
                    new string('c', 44),
                    $"chan:{index}",
                    Outgoing: true,
                    $"Сообщение в диалоге {index}",
                    DirectMessageStatus.Delivered,
                    clock.UtcNow,
                    clock.UtcNow),
                cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Медиана замеров: одиночные всплески не должны решать исход.</summary>
    private static long Median(List<long> values)
    {
        if (values.Count == 0)
        {
            return 0;
        }

        var sorted = values.OrderBy(value => value).ToList();
        return sorted[sorted.Count / 2];
    }

    /// <summary>Текст для проверки орфографии: слова и опечатки.</summary>
    private static string BuildText(int words)
    {
        var samples = new[]
        {
            "Машына", "машина", "комментарий", "новость", "канал", "телефон",
            "правильно", "ошибка", "слово", "проверка", "орфография", "текст",
        };

        var builder = new System.Text.StringBuilder();
        for (var index = 0; index < words; index++)
        {
            if (index > 0)
            {
                builder.Append(' ');
            }

            builder.Append(samples[index % samples.Length]);
        }

        return builder.ToString();
    }
}

/// <summary>Отчёт стенда замеров интерфейса: измеренные показатели и их бюджеты.</summary>
internal sealed class UiBenchReport
{
    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset FinishedAt { get; set; }

    public string Machine { get; set; } = string.Empty;

    public string Os { get; set; } = string.Empty;

    public int Processor { get; set; }

    public string Runtime { get; set; } = string.Empty;

    /// <summary>Сколько постов наполнило ленту.</summary>
    public int Posts { get; set; }

    /// <summary>Наполнение базы, мс.</summary>
    public long SetupMs { get; set; }

    /// <summary>Открытие кэшированной ленты, мс (бюджет 700 мс).</summary>
    public long FeedLoadMs { get; set; }

    /// <summary>Повторное открытие ленты, мс.</summary>
    public long FeedWarmLoadMs { get; set; }

    /// <summary>Сколько постов в одной странице.</summary>
    public int FeedPageItems { get; set; }

    /// <summary>Есть ли ещё страницы за текущей.</summary>
    public bool FeedHasMore { get; set; }

    /// <summary>Догрузка всех страниц, мс.</summary>
    public long FeedAllMs { get; set; }

    /// <summary>Сколько страниц пришлось загрузить.</summary>
    public int FeedPages { get; set; }

    /// <summary>Стоимость одной страницы, мс (кадр прокрутки — 16 мс).</summary>
    public long FeedPageMs { get; set; }

    /// <summary>Сколько карточек в ленте.</summary>
    public int FeedItems { get; set; }

    /// <summary>Сколько страниц прошло через хранилище.</summary>
    public int FeedStorePages { get; set; }

    /// <summary>Первая страница хранилища, мс.</summary>
    public long FeedStorePageFirstMs { get; set; }

    /// <summary>Медианная страница хранилища, мс.</summary>
    public long FeedStorePageMedianMs { get; set; }

    /// <summary>Последняя страница хранилища, мс.</summary>
    public long FeedStorePageLastMs { get; set; }

    /// <summary>Медианная страница через модель представления, мс.</summary>
    public long FeedViewPageMedianMs { get; set; }

    /// <summary>Медианная страница на прогретой базе, мс.</summary>
    public long FeedWarmPageMedianMs { get; set; }

    /// <summary>Медианное время построения карточек страницы, мс.</summary>
    public long FeedCardMedianMs { get; set; }

    /// <summary>Худшее время построения карточек страницы, мс.</summary>
    public long FeedCardMaxMs { get; set; }

    /// <summary>Худшая страница на прогретой базе, мс.</summary>
    public long FeedWarmPageMaxMs { get; set; }

    /// <summary>Худшая страница через модель представления, мс.</summary>
    public long FeedViewPageMaxMs { get; set; }

    /// <summary>Выборка постов страницы из базы, мс.</summary>
    public long FeedStoreQueryMs { get; set; }

    /// <summary>Счётчики комментариев страницы, мс.</summary>
    public long FeedStoreCountsMs { get; set; }

    /// <summary>Локальное сохранение публикации, мс (бюджет 300 мс).</summary>
    public long PublishSaveMs { get; set; }

    public bool PublishSaved { get; set; }

    /// <summary>Словарь доступен.</summary>
    public bool SpellAvailable { get; set; }

    /// <summary>Проверка тысячи слов, мс.</summary>
    public long SpellCheckMs { get; set; }

    /// <summary>Проверка на слово, мс (бюджет 150 мс).</summary>
    public double SpellMsPerWord { get; set; }

    public int SpellIssues { get; set; }

    /// <summary>Подсказка по одному слову, мс.</summary>
    public long SpellSuggestionMs { get; set; }

    public int SpellSuggestions { get; set; }

    public bool PlayerOpened { get; set; }

    /// <summary>Отклик перемотки до первого кадра, мс (бюджет 300 мс).</summary>
    public long SeekResponseMs { get; set; }

    /// <summary>Худший отклик перемотки из пяти замеров, мс.</summary>
    public long SeekResponseMaxMs { get; set; }

    /// <summary>Уточнение до точного кадра после перемотки, мс.</summary>
    public long SeekRefineMs { get; set; }

    public long SeekTargetMs { get; set; }

    public long SeekPositionMs { get; set; }

    public bool SeekFrameReady { get; set; }

    /// <summary>Управляемая память после загрузки ленты, МБ.</summary>
    public double ManagedMb { get; set; }

    /// <summary>Рабочий набор процесса, МБ.</summary>
    public double WorkingSetMb { get; set; }

    public bool Ok { get; set; }

    public long ElapsedMs { get; set; }
}
