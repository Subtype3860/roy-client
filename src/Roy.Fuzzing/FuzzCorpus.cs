using System.Text;
using System.Text.Json.Nodes;
using Roy.Core.Calls;
using Roy.Core.Channels;
using Roy.Core.Identity;
using Roy.Core.Media;
using Roy.Core.Protocol;
using Roy.Infrastructure.Crypto;
using Roy.Infrastructure.Media;

namespace Roy.Fuzzing;

/// <summary>
/// Образец корпуса фаззинга: байты входа и имя парсера, которому они подаются.
/// Strict — образец сверяется с файлом корпуса байт в байт; для медиа-образцов
/// это невозможно: кодер фото и видео даёт разные байты на разных платформах,
/// поэтому эталон заморожен в репозитории.
/// </summary>
public sealed record FuzzSeed(string Name, string Parser, byte[] Data, bool Strict = true);

/// <summary>
/// Корпус фаззинга (AC-13, §13): валидные образцы, которые мутирует фазер.
/// Образцы собираются теми же кодировщиками, что и приложение, поэтому корпус
/// всегда соответствует коду и не расходится с ним после правок.
///
/// Копия корпуса лежит в репозитории: `tests/Roy.Core.Tests/corpus` — файлы
/// в base64, чтобы в истории не оставалось двоичных файлов.
/// </summary>
public static class FuzzCorpus
{
    /// <summary>Каталог корпуса рядом с тестами.</summary>
    public const string DirectoryName = "corpus";

    /// <summary>Имя канала в образцах.</summary>
    private const string Channel = "chan-fuzz-0001";

    /// <summary>Парсеры CBOR: событие, сегмент, указатель и головы.</summary>
    public const string ParserCbor = "cbor";

    /// <summary>Парсер контейнера WebM и профиля публикации.</summary>
    public const string ParserWebm = "webm";

    /// <summary>Парсер контейнера WebP и профиля фото.</summary>
    public const string ParserWebp = "webp";

    /// <summary>Парсеры JSON: манифест, событие и сигналы звонка.</summary>
    public const string ParserJson = "json";

    /// <summary>Парсеры текстовых ссылок: инвайт, перенос ключа, ICE-параметры.</summary>
    public const string ParserText = "text";

    /// <summary>Все образцы корпуса.</summary>
    public static IReadOnlyList<FuzzSeed> Seeds()
    {
        var seeds = new List<FuzzSeed>();

        // Ролик в WebM: разбор контейнера и проверка профиля публикации.
        // Эталон лежит в репозитории: кодер видео даёт разные байты на разных
        // платформах, а корпус фазера должен быть одинаковым везде.
        seeds.Add(new FuzzSeed(
            "webm-video",
            ParserWebm,
            TryReadStored("webm-video") ?? DemoVideoFactory.CreateSampleWebm(160, 90, 4),
            Strict: false));

        // Фото в WebP: разбор RIFF и проверка профиля фото.
        var photo = new SkiaMediaPipeline().ConvertPhoto(DemoImageFactory.CreateSamplePng(64, 48));
        seeds.Add(new FuzzSeed(
            "webp-photo",
            ParserWebp,
            TryReadStored("webp-photo") ?? photo?.Photo ?? throw new InvalidOperationException("фото не сконвертировано"),
            Strict: false));

        // Сегмент журнала в каноническом CBOR.
        var segment = new JournalSegment(
            JournalSegment.CurrentVersion,
            Channel,
            [[1, 2, 3, 4]],
            [[5, 6, 7]],
            DateTimeOffset.UnixEpoch);
        seeds.Add(new FuzzSeed("cbor-segment", ParserCbor, segment.Encode()));

        // Указатель на сегмент — значение DHT.
        var pointer = new SegmentPointer(
            Channel,
            "hash-segment-0001",
            "hash-torrent-0001",
            ["head-0001"],
            1,
            4096,
            DateTimeOffset.UnixEpoch);
        seeds.Add(new FuzzSeed("cbor-pointer", ParserCbor, pointer.Encode()));

        // Головы канала — значение DHT.
        var heads = new ChannelHeads(Channel, ["head-0001"], [pointer], DateTimeOffset.UnixEpoch);
        seeds.Add(new FuzzSeed("cbor-heads", ParserCbor, heads.Encode()));

        // Манифест канала в JSON.
        var manifest = new ChannelManifest(
            Channel,
            ProtocolVersion.Current,
            1,
            new ManifestOwner("ed25519-owner", "x25519-owner"),
            "Канал фаззинга",
            "Образец манифеста для фаззинга разбора.",
            "seed-0001",
            [new ManifestAuthor("ed25519-owner", "x25519-owner", ManifestRoles.Owner)],
            ChannelManifest.DefaultPostingPolicy,
            DateTimeOffset.UnixEpoch);
        seeds.Add(new FuzzSeed("json-manifest", ParserJson, Encoding.UTF8.GetBytes(manifest.BuildPayload().ToJsonString())));

        // Событие журнала в JSON.
        var evt = new ChannelEvent
        {
            Id = "event-0001",
            Type = EventTypes.PostCreate,
            Channel = Channel,
            Author = "ed25519-owner",
            Epoch = 1,
            Lamport = 1,
            Parents = ["parent-0001"],
            CreatedAt = DateTimeOffset.UnixEpoch,
            Body = new JsonObject
            {
                ["text"] = "Новость для фаззинга разбора.",
                ["allowComments"] = true,
            },
        };
        seeds.Add(new FuzzSeed("json-event", ParserJson, Encoding.UTF8.GetBytes(evt.BuildPayload().ToJsonString())));

        // Сигнал звонка с SDP: битый SDP проверяется разбором сигнала.
        var offer = new CallOfferPayload(
            "call-0001",
            SampleSdp,
            CallSlots.ToCallee,
            "peer-a",
            "peer-b",
            CallMediaKinds.Video,
            "192.168.1.10:5000");
        seeds.Add(new FuzzSeed("json-call", ParserJson, Encoding.UTF8.GetBytes(CallSignalCodec.ToJson(offer).ToJsonString())));

        // Ссылка-инвайт канала: токен с телом манифеста. Подпись в образце
        // фиксированная: фазер проверяет разбор ссылки, а подпись проверяется
        // при приёме инвайта. Ключи тоже фиксированные, иначе корпус менялся бы
        // от запуска к запуску.
        var keys = new IdentityKeyPair(
            Pattern(32, 0),
            Pattern(64, 32),
            Pattern(32, 96),
            Pattern(32, 128));
        var inviteDraft = new ChannelInvite(
            1,
            Channel,
            1,
            "ed25519-owner",
            "Канал фаззинга",
            "Образец инвайта для фаззинга разбора.",
            "seed-0001",
            ["192.168.1.10:9000"],
            DateTimeOffset.UnixEpoch.AddDays(1),
            SingleUse: false);

        var invite = inviteDraft with
        {
            Token = Hashing.Base64Url(CanonicalJson.Serialize(inviteDraft.BuildPayload()))
                + "."
                + Hashing.Base64Url(Pattern(64, 160)),
        };
        seeds.Add(new FuzzSeed("text-invite", ParserText, Encoding.UTF8.GetBytes(invite.ToUri())));

        // Часть 1 переноса личности: ключи устройства в URI.
        var part = new IdentityKeyPart(
            1,
            Channel,
            "fingerprint-0001",
            keys.Ed25519PublicKey,
            keys.X25519PublicKey,
            keys.Ed25519SecretKey,
            keys.X25519SecretKey,
            DateTimeOffset.UnixEpoch);
        seeds.Add(new FuzzSeed("text-key-uri", ParserText, Encoding.UTF8.GetBytes(IdentityTransfer.BuildKeyUri(part, passphrase: null))));

        // Параметры STUN и TURN.
        seeds.Add(new FuzzSeed(
            "text-ice",
            ParserText,
            Encoding.UTF8.GetBytes("stun:stun.example.org:3478\nturn:turn.example.org:3478\nturn:user@example.org:3478\n")));

        return seeds;
    }

    /// <summary>
    /// Читает эталонный образец из корпуса рядом с программой; null — файла нет.
    /// </summary>
    private static byte[]? TryReadStored(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, DirectoryName, name + ".b64");

        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return Convert.FromBase64String(File.ReadAllText(path).Trim());
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>Фиксированные байты ключа: корпус должен быть одинаковым от запуска к запуску.</summary>
    private static byte[] Pattern(int length, int offset)
    {
        var bytes = new byte[length];
        for (var index = 0; index < bytes.Length; index++)
        {
            bytes[index] = (byte)(offset + index + 1);
        }

        return bytes;
    }

    /// <summary>Образец SDP для сигнала звонка.</summary>
    public const string SampleSdp =
        "v=0\r\no=- 0 0 IN IP4 127.0.0.1\r\ns=roy\r\nt=0 0\r\na=group:BUNDLE 0\r\n"
        + "m=video 9 UDP/TLS/RTP/SAVPF 96\r\nc=IN IP4 0.0.0.0\r\na=rtpmap:96 VP9/90000\r\n"
        + "m=audio 9 UDP/TLS/RTP/SAVPF 111\r\nc=IN IP4 0.0.0.0\r\na=rtpmap:111 opus/48000/2\r\n";
}
