using System.Text;
using System.Text.Json.Nodes;
using Roy.Application.UseCases;
using Roy.Core.Protocol;
using Roy.Infrastructure.Storage;

namespace Roy.Core.Tests;

/// <summary>
/// Сегменты журнала (§5.11): канонический CBOR, упаковка в торрент v2,
/// указатели и головы канала, проверка содержимого получателем.
/// </summary>
public sealed class JournalSegmentTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "segments-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void Канонический_CBOR_сортирует_ключи_карты()
    {
        var first = Cbor.EncodeMap(
        [
            new KeyValuePair<string, Action<CborWriter>>("b", writer => writer.WriteUint(2)),
            new KeyValuePair<string, Action<CborWriter>>("a", writer => writer.WriteUint(1)),
        ]);

        var second = Cbor.EncodeMap(
        [
            new KeyValuePair<string, Action<CborWriter>>("a", writer => writer.WriteUint(1)),
            new KeyValuePair<string, Action<CborWriter>>("b", writer => writer.WriteUint(2)),
        ]);

        // Порядок ключей не влияет на байты: канонический CBOR (§4.2.1).
        Assert.Equal(first, second);
        Assert.Equal(0xA2, first[0]);

        Assert.True(Cbor.TryDecode(first, out var value, out var error), error);
        var map = Assert.IsType<CborValue.Map>(value);
        Assert.Equal(
            ["a", "b"],
            map.Items.Select(pair => ((CborValue.Text)pair.Key).Value).ToArray());
    }

    [Fact]
    public void CBOR_разбирает_значения_обратно()
    {
        var encoded = Cbor.EncodeMap(
        [
            new KeyValuePair<string, Action<CborWriter>>("n", writer => writer.WriteInt(-7)),
            new KeyValuePair<string, Action<CborWriter>>("u", writer => writer.WriteUint(300)),
            new KeyValuePair<string, Action<CborWriter>>("t", writer => writer.WriteText("канал")),
            new KeyValuePair<string, Action<CborWriter>>("b", writer => writer.WriteBytes([1, 2, 3])),
            new KeyValuePair<string, Action<CborWriter>>("ok", writer => writer.WriteBool(true)),
            new KeyValuePair<string, Action<CborWriter>>("nil", writer => writer.WriteNull()),
            new KeyValuePair<string, Action<CborWriter>>("arr", writer =>
            {
                writer.WriteArrayHeader(2);
                writer.WriteUint(1);
                writer.WriteText("два");
            }),
        ]);

        Assert.True(Cbor.TryDecode(encoded, out var value, out var error), error);
        var map = Assert.IsType<CborValue.Map>(value);

        Assert.Equal(7, map.Items.Count);
        Assert.Contains(map.Items, pair => pair.Key is CborValue.Text { Value: "n" }
            && pair.Value is CborValue.Negative { Value: -7 });
        Assert.Contains(map.Items, pair => pair.Key is CborValue.Text { Value: "u" }
            && pair.Value is CborValue.Unsigned { Value: 300 });
        Assert.Contains(map.Items, pair => pair.Key is CborValue.Text { Value: "t" }
            && pair.Value is CborValue.Text { Value: "канал" });
        Assert.Contains(map.Items, pair => pair.Key is CborValue.Text { Value: "b" }
            && pair.Value is CborValue.Bytes { Value: [1, 2, 3] });
    }

    [Fact]
    public void CBOR_отклоняет_данные_с_лишними_байтами()
    {
        var encoded = Cbor.EncodeMap(
        [
            new KeyValuePair<string, Action<CborWriter>>("a", writer => writer.WriteUint(1)),
        ]);

        var spoiled = encoded.Append((byte)0x00).ToArray();

        Assert.False(Cbor.TryDecode(spoiled, out _, out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public async Task Сегмент_кодируется_и_разбирается_без_потерь()
    {
        var ct = TestContext.Current.CancellationToken;
        using var node = new TestNode(_root, "a");
        var bootstrap = await node.Bootstrap.RunAsync(ct);
        var post = await node.Publish.RunInChannelAsync("Событие журнала", bootstrap.Identity.ChannelId, ct);

        var segments = new JournalSegments(node.Store, node.Signer);
        var built = segments.Build(bootstrap.Identity.ChannelId, [post], DateTimeOffset.UtcNow);
        var segment = Assert.Single(built);

        var content = segment.Encode();
        Assert.True(JournalSegment.TryDecode(content, out var decoded, out var error), error);
        Assert.NotNull(decoded);
        Assert.Equal(bootstrap.Identity.ChannelId, decoded!.Channel);
        Assert.Single(decoded.Events);
        Assert.Equal(segment.ContentHash, Hashing.Sha256Hex(content));
    }

    [Fact]
    public void Сегмент_с_неизвестной_версией_не_принимается()
    {
        var segment = new JournalSegment(99, "chan:test", [], [], DateTimeOffset.UtcNow);

        Assert.False(JournalSegment.TryDecode(segment.Encode(), out _, out var error));
        Assert.Equal("segment-unsupported-version", error);
    }

    [Fact]
    public void Сегмент_с_лишними_событиями_не_принимается()
    {
        var events = Enumerable.Range(0, JournalSegment.MaxEventCount + 1)
            .Select(index => Encoding.UTF8.GetBytes("event-" + index))
            .ToArray();

        var segment = new JournalSegment(1, "chan:test", events, [], DateTimeOffset.UtcNow);

        Assert.False(JournalSegment.TryDecode(segment.Encode(), out _, out var error));
        Assert.Equal("segment-too-many-events", error);
    }

    [Fact]
    public void Сегмент_больше_256_КБ_не_принимается()
    {
        var events = Enumerable.Range(0, 3)
            .Select(index => new byte[JournalSegment.MaxSizeBytes / 2])
            .ToArray();

        var segment = new JournalSegment(1, "chan:test", events, [], DateTimeOffset.UtcNow);

        Assert.True(segment.Encode().Length > JournalSegment.MaxSizeBytes);
        Assert.False(JournalSegment.TryDecode(segment.Encode(), out _, out var error));
        Assert.Equal("segment-too-large", error);
    }

    [Fact]
    public void Сегмент_упакован_в_торрент_v2_и_проверяется()
    {
        var segment = new JournalSegment(1, "chan:test", [Encoding.UTF8.GetBytes("{}")], [], DateTimeOffset.UtcNow);
        var content = segment.Encode();

        var pack = SegmentTorrent.Pack(content);

        // Инфохэш один и тот же у всех пиров: упаковка не зависит от устройства.
        Assert.Equal(pack.Infohash, SegmentTorrent.Pack(content).Infohash);
        Assert.True(SegmentTorrent.TryVerify(content, pack.Infohash, out var error), error);
        Assert.False(SegmentTorrent.TryVerify(content, new string('0', 64), out var mismatch));
        Assert.Equal("segment-torrent-hash-mismatch", mismatch);
    }

    [Fact]
    public void Указатель_сегмента_разбирается_и_сохраняет_головы()
    {
        var pointer = new SegmentPointer(
            "chan:test",
            "hash-1",
            "torrent-1",
            ["head-1", "head-2"],
            7,
            1024,
            DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));

        Assert.True(SegmentPointer.TryDecode(pointer.Encode(), out var decoded, out var error), error);
        Assert.NotNull(decoded);
        Assert.Equal(pointer.Channel, decoded!.Channel);
        Assert.Equal(pointer.SegmentHash, decoded.SegmentHash);
        Assert.Equal(pointer.TorrentHash, decoded.TorrentHash);
        Assert.Equal(pointer.Heads, decoded.Heads);
        Assert.Equal(pointer.EventCount, decoded.EventCount);
        Assert.Equal(pointer.SizeBytes, decoded.SizeBytes);
        Assert.Equal(pointer.CreatedAt, decoded.CreatedAt);
    }

    [Fact]
    public void Указатель_без_торрента_не_принимается()
    {
        var pointer = new SegmentPointer("chan:test", "hash-1", "", [], 0, 0, DateTimeOffset.UtcNow);

        Assert.False(SegmentPointer.TryDecode(pointer.Encode(), out _, out var error));
        Assert.Equal("pointer-incomplete", error);
    }

    [Fact]
    public void Головы_и_указатели_канала_разбираются_без_потерь()
    {
        var pointer = new SegmentPointer(
            "chan:test",
            "hash-1",
            "torrent-1",
            ["head-1"],
            1,
            100,
            DateTimeOffset.UtcNow);

        var heads = new ChannelHeads("chan:test", ["head-1"], [pointer], DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));

        Assert.True(ChannelHeads.TryDecode(heads.Encode(), out var decoded, out var error), error);
        Assert.NotNull(decoded);
        Assert.Equal(heads.Channel, decoded!.Channel);
        Assert.Equal(heads.Heads, decoded.Heads);
        Assert.Equal(heads.UpdatedAt, decoded.UpdatedAt);

        var segment = Assert.Single(decoded.Segments);
        Assert.Equal(pointer.SegmentHash, segment.SegmentHash);
        Assert.Equal(pointer.TorrentHash, segment.TorrentHash);
    }

    [Fact]
    public async Task Головы_канала_вычисляются_по_родителям()
    {
        var ct = TestContext.Current.CancellationToken;
        using var node = new TestNode(_root, "a");
        var bootstrap = await node.Bootstrap.RunAsync(ct);
        var channelId = bootstrap.Identity.ChannelId;

        var first = await node.Publish.RunInChannelAsync("Первое", channelId, ct);
        var second = await node.Publish.RunInChannelAsync("Второе", channelId, ct);

        var heads = JournalSegments.ComputeHeads([first, second]);

        // Второе событие ссылается на первое, поэтому голова одна — второе.
        Assert.Contains(second.Id, heads);
        Assert.DoesNotContain(first.Id, heads);
    }

    [Fact]
    public async Task Сегмент_принимается_только_из_своего_канала()
    {
        var ct = TestContext.Current.CancellationToken;
        using var node = new TestNode(_root, "a");
        using var other = new TestNode(_root, "b");

        var bootstrap = await node.Bootstrap.RunAsync(ct);
        var otherBootstrap = await other.Bootstrap.RunAsync(ct);

        // Событие чужого канала внутри сегмента не принимается (§5.11).
        var foreign = await other.Publish.RunInChannelAsync("Чужой текст", otherBootstrap.Identity.ChannelId, ct);
        var segments = new JournalSegments(node.Store, node.Signer);
        var segment = segments.Build(bootstrap.Identity.ChannelId, [foreign], DateTimeOffset.UtcNow)[0];

        var check = await segments.VerifyAsync(segment, ct);

        Assert.Empty(check.Accepted);
        Assert.Contains(check.Rejections, reason => reason.Contains("foreign-event", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Событие_сегмента_проходит_проверку_подписи_и_роли()
    {
        var ct = TestContext.Current.CancellationToken;
        using var node = new TestNode(_root, "a");
        var bootstrap = await node.Bootstrap.RunAsync(ct);
        var channelId = bootstrap.Identity.ChannelId;

        var post = await node.Publish.RunInChannelAsync("Текст", channelId, ct);
        var segments = new JournalSegments(node.Store, node.Signer);
        var segment = segments.Build(channelId, [post], DateTimeOffset.UtcNow)[0];

        var check = await segments.VerifyAsync(segment, ct);

        Assert.True(check.IsAccepted, string.Join(", ", check.Rejections));
        Assert.Equal(post.Id, Assert.Single(check.Accepted).Id);
    }

    [Fact]
    public async Task Подменённое_содержимое_сегмента_отклоняется()
    {
        var ct = TestContext.Current.CancellationToken;
        using var node = new TestNode(_root, "a");
        var bootstrap = await node.Bootstrap.RunAsync(ct);
        var channelId = bootstrap.Identity.ChannelId;

        var post = await node.Publish.RunInChannelAsync("Текст", channelId, ct);
        var segments = new JournalSegments(node.Store, node.Signer);
        var segment = segments.Build(channelId, [post], DateTimeOffset.UtcNow)[0];
        var pointer = JournalSegments.PointerOf(segment);

        var spoiled = segment.Encode();
        spoiled[^1] ^= 0xFF;

        Assert.NotEqual(pointer.SegmentHash, Hashing.Sha256Hex(spoiled));
        Assert.False(SegmentTorrent.TryVerify(spoiled, pointer.TorrentHash, out var error));
        Assert.Equal("segment-torrent-hash-mismatch", error);
    }

    [Fact]
    public async Task Указатель_сегмента_несёт_инфохэш_торрента()
    {
        var ct = TestContext.Current.CancellationToken;
        using var node = new TestNode(_root, "a");
        var bootstrap = await node.Bootstrap.RunAsync(ct);
        var channelId = bootstrap.Identity.ChannelId;

        var post = await node.Publish.RunInChannelAsync("Текст", channelId, ct);
        var segments = new JournalSegments(node.Store, node.Signer);
        var segment = segments.Build(channelId, [post], DateTimeOffset.UtcNow)[0];

        var pointer = JournalSegments.PointerOf(segment);
        var pack = SegmentTorrent.Pack(segment.Encode());

        Assert.Equal(pack.Infohash, pointer.TorrentHash);
        Assert.Equal(segment.Encode().Length, pointer.SizeBytes);
        Assert.Equal(1, pointer.EventCount);
    }

    [Fact]
    public async Task Событие_сегмента_сохраняется_в_локальном_хранилище()
    {
        var ct = TestContext.Current.CancellationToken;
        using var node = new TestNode(_root, "a");
        var bootstrap = await node.Bootstrap.RunAsync(ct);
        var channelId = bootstrap.Identity.ChannelId;

        var post = await node.Publish.RunInChannelAsync("Текст", channelId, ct);
        var segments = new JournalSegments(node.Store, node.Signer);
        var segment = segments.Build(channelId, [post], DateTimeOffset.UtcNow)[0];

        await node.Store.SaveSegmentAsync(channelId, segment.ContentHash, segment.Encode(), ct);
        var stored = await node.Store.LoadSegmentAsync(segment.ContentHash, ct);

        Assert.NotNull(stored);
        Assert.Equal(segment.Encode(), stored);
    }
}
