using System.Text.Json.Nodes;
using Roy.Application.Feed;
using Roy.Core.Channels;
using Roy.Core.Identity;
using Roy.Core.Media;
using Roy.Core.Messages;
using Roy.Core.Protocol;
using Roy.Core.Spelling;

namespace Roy.Application.Abstractions;

/// <summary>Генерация пар ключей Ed25519 и X25519.</summary>
public interface IKeyGenerator
{
    IdentityKeyPair Generate();
}

/// <summary>Метаданные личности в локальном хранилище: открытые ключи и зашифрованный секрет.</summary>
public sealed record IdentityMetadata(
    string Fingerprint,
    string ChannelId,
    string Ed25519PublicKey,
    string X25519PublicKey,
    byte[] EncryptedSecret);

/// <summary>Хранилище личности устройства (§5.3).</summary>
public interface IIdentityVault
{
    Task<Identity> GetOrCreateAsync(CancellationToken cancellationToken = default);

    Task<Identity?> LoadAsync(CancellationToken cancellationToken = default);

    /// <summary>Экспорт личности по явному действию пользователя (ID-05, P0).</summary>
    Task<IdentityExport> ExportAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Импорт личности с другого устройства (ID-05): две активные копии ключа запрещены,
    /// поэтому импорт отклоняется, если такой ключ уже активен на устройстве.
    /// </summary>
    Task<IdentityImportResult> ImportAsync(IdentityKeyPart part, CancellationToken cancellationToken = default);
}

public sealed record IdentityExport(string Fingerprint, string ChannelId, byte[] EncryptedSecret);

/// <summary>Результат импорта личности (ID-05).</summary>
public sealed record IdentityImportResult(bool Imported, string? Error, string? Fingerprint = null, string? ChannelId = null);

/// <summary>Локальное хранилище: личность, манифесты, события, настройки (§5.6, §7.2).</summary>
public interface ILocalStore
{
    Task SaveIdentityAsync(IdentityMetadata metadata, CancellationToken cancellationToken = default);

    Task<IdentityMetadata?> LoadIdentityAsync(CancellationToken cancellationToken = default);

    Task SaveManifestAsync(ChannelManifest manifest, byte[] signature, CancellationToken cancellationToken = default);

    /// <summary>Сохраняет обложку канала: событие и описание раздачи файла (§5.11).</summary>
    Task SaveChannelCoverAsync(string channelId, string eventId, string attachmentJson, CancellationToken cancellationToken = default);

    /// <summary>Обложка канала; null — обложки нет.</summary>
    Task<ChannelCover?> LoadChannelCoverAsync(string channelId, CancellationToken cancellationToken = default);

    Task<ChannelManifest?> LoadManifestAsync(string channelId, CancellationToken cancellationToken = default);

    /// <summary>Подпись доверенного манифеста — признак конфликта равной эпохи (§5.4).</summary>
    Task<byte[]?> LoadManifestSignatureAsync(string channelId, CancellationToken cancellationToken = default);

    Task SaveEventAsync(SignedEvent evt, DateTimeOffset receivedAt, CancellationToken cancellationToken = default);

    /// <summary>Сохраняет сегмент журнала по его идентификатору (§5.11).</summary>
    Task SaveSegmentAsync(string channelId, string hash, byte[] content, CancellationToken cancellationToken = default);

    /// <summary>Забирает сохранённый сегмент журнала; null — сегмента нет.</summary>
    Task<byte[]?> LoadSegmentAsync(string hash, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StoredEvent>> LoadEventsAsync(string channelId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Страница новостей канала из локальной базы: посты по времени убывания.
    /// Лента грузит список постранично, иначе тысяча постов забивает память и
    /// тормозит прокрутку (FE-06). Курсор задаёт границу: берутся посты,
    /// которые идут после указанного, поэтому стоимость страницы не зависит
    /// от глубины ленты.
    /// </summary>
    Task<IReadOnlyList<StoredEvent>> LoadPostEventsPageAsync(
        string channelId,
        FeedPosition? before,
        int limit,
        CancellationToken cancellationToken = default);

    /// <summary>Сколько комментариев у новости (CM-01, FE-02).</summary>
    Task<int> CountCommentsAsync(string channelId, string postId, CancellationToken cancellationToken = default);

    /// <summary>Идентификаторы каналов, на которые устройство подписано.</summary>
    Task<IReadOnlyList<string>> LoadSubscribedChannelsAsync(CancellationToken cancellationToken = default);

    Task SubscribeAsync(string channelId, CancellationToken cancellationToken = default);

    /// <summary>Отписка: канал скрывается из ленты, сохранённые данные не удаляются (CH-08).</summary>
    Task UnsubscribeAsync(string channelId, CancellationToken cancellationToken = default);

    /// <summary>Событие по идентификатору — для проверки эквивокации (§5.3).</summary>
    Task<StoredEvent?> LoadEventAsync(string eventId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Удаляет комментарии к новости: автор закрыл комментарии (CM-03).
    /// Комментарии, пришедшие раньше новости, снимаются с публикации.
    /// </summary>
    Task DeleteCommentsAsync(string channelId, string postId, CancellationToken cancellationToken = default);

    /// <summary>Помечает ранее сохранённые события автора как архив после исключения (AU-05).</summary>
    Task ArchiveAuthorEventsAsync(string channelId, string author, CancellationToken cancellationToken = default);

    /// <summary>Идентификаторы родителей события — для проверки циклов (§5.11).</summary>
    Task<IReadOnlyList<string>> LoadParentIdsAsync(string channelId, string eventId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Головы канала: события, на которые не ссылается ни одно другое событие канала.
    /// Новое событие наследует их как родителей — журнал остаётся связным (§5.11).
    /// </summary>
    Task<IReadOnlyList<string>> LoadChannelHeadsAsync(string channelId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Событие того же автора с тем же счётчиком lamport, но другим id —
    /// признак двух активных копий ключа (§5.4, ID-05).
    /// </summary>
    Task<StoredEvent?> LoadForkCandidateAsync(string channelId, string author, long lamport, CancellationToken cancellationToken = default);

    /// <summary>Следующее значение счётчика Lamport для канала (§5.4).</summary>
    Task<long> NextLamportAsync(string channelId, CancellationToken cancellationToken = default);

    Task SetSettingAsync(string key, string value, CancellationToken cancellationToken = default);

    Task<string?> GetSettingAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>Блокировка канала, автора или пира (CH-08).</summary>
    Task SaveBlockAsync(ChannelBlock block, CancellationToken cancellationToken = default);

    Task RemoveBlockAsync(string kind, string target, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ChannelBlock>> LoadBlocksAsync(CancellationToken cancellationToken = default);

    /// <summary>Одноразовые приглашения авторов, выданные этим устройством (AU-03).</summary>
    Task SaveAuthorInviteAsync(AuthorInviteGrant grant, CancellationToken cancellationToken = default);

    Task<AuthorInviteGrant?> LoadAuthorInviteAsync(string nonce, CancellationToken cancellationToken = default);

    Task UpdateAuthorInviteAsync(AuthorInviteGrant grant, CancellationToken cancellationToken = default);

    /// <summary>Наблюдённые активации приглашений — признак одноразовости (AU-03).</summary>
    Task SaveInviteActivationAsync(InviteActivation activation, CancellationToken cancellationToken = default);

    /// <summary>Запись локальной истории личных сообщений (§5.9, DM-03).</summary>
    Task SaveDirectMessageAsync(DirectMessageRecord record, CancellationToken cancellationToken = default);

    /// <summary>История личных сообщений с собеседником, по времени отправки.</summary>
    Task<IReadOnlyList<DirectMessageRecord>> LoadDirectMessagesAsync(string peerEd25519Key, CancellationToken cancellationToken = default);

    /// <summary>Обновление статуса личного сообщения: «отправлено», «доставлено», «ошибка».</summary>
    Task UpdateDirectMessageStatusAsync(string id, DirectMessageStatus status, DateTimeOffset? deliveredAt, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<InviteActivation>> LoadInviteActivationsAsync(string channelId, CancellationToken cancellationToken = default);
}

/// <summary>Событие в локальном хранилище: подпись, момент первого получения и признак архива (AU-05).</summary>
public sealed record StoredEvent(SignedEvent Event, DateTimeOffset ReceivedAt, bool Archived = false);


/// <summary>Результат конвертации фото: полноразмерный WebP, превью и хеши (§5.7).</summary>
public sealed record PhotoConversionResult(
    byte[] Photo,
    byte[] Preview,
    int Width,
    int Height,
    string Sha256,
    string PreviewSha256);

/// <summary>
/// Конвейер конвертации медиа (§5.8): фото всегда перекодируется в статичный WebP,
/// метаданные удаляются, превью готовится отдельно.
/// </summary>
public interface IMediaPipeline
{
    /// <summary>Конвертирует исходное фото в WebP и превью; null — файл не декодируется.</summary>
    PhotoConversionResult? ConvertPhoto(byte[] source);
}

/// <summary>
/// Правка кадра фотографии (§5.8, ME-01…ME-05): кадрирование, поворот и масштаб.
/// Правка применяется к исходнику до конвертации в WebP.
/// </summary>
public interface IPhotoEditor
{
    /// <summary>Применяет правку к фотографии; null — исходник не декодируется.</summary>
    byte[]? Apply(byte[] source, MediaEdit edit);
}

/// <summary>
/// Результат конвертации видео (§5.7): готовый файл WebM с VP9 и, если был,
/// аудиодорожкой Opus.
/// </summary>
public sealed record VideoConversionResult(
    bool Converted,
    string? Error,
    byte[]? Content,
    int Width,
    int Height,
    long DurationMs,
    bool HasAudio)
{
    /// <summary>
    /// Время конвертации, мс: показывается пользователю и попадает в отчёт
    /// о бюджете (§10.1, AC-22).
    /// </summary>
    public long ElapsedMs { get; init; }

    /// <summary>Выбранный профиль публикации: 1080p, 720p или 480p (AC-22).</summary>
    public string Profile { get; init; } = "1080p";

    /// <summary>
    /// Измеренная стоимость декодирования исходника на кадр, мс. От профиля
    /// результата не зависит (§10.1, AC-22).
    /// </summary>
    public double DecodeMsPerFrame { get; init; }

    /// <summary>
    /// Измеренная стоимость кодирования одного мегапикселя кадра, мс (§10.1, AC-22).
    /// </summary>
    public double EncodeMsPerMegapixel { get; init; }
}

/// <summary>
/// Конвейер конвертации видео (§5.7, MD-02, MD-15): исходник всегда
/// перекодируется в WebM — видеодорожка VP9, аудиодорожка Opus, не длиннее
/// 180 секунд, до 1080p и 30 fps. Проверка исходника и результата — по §5.8.
/// </summary>
public interface IVideoPipeline
{
    /// <summary>
    /// Конвертирует исходное видео в WebM по профилю публикации.
    /// </summary>
    /// <param name="edit">Правка времени: обрезка по длительности и отключение звука (ME-04).</param>
    /// <param name="frameEdit">Правка кадра: кадрирование и поворот (ME-01…ME-05).</param>
    VideoConversionResult ConvertVideo(byte[] source, VideoEdit? edit = null, MediaEdit? frameEdit = null);
}

/// <summary>Файл, выбранный пользователем для вложения в новость (§9.7).</summary>
public sealed record PickedFile(string Name, byte[] Content);

/// <summary>
/// Выбор файла для вложения (§9.7). На настольной ОС открывается системный
/// диалог, на телефоне — системный выборщик; пустой список — отмена выбора.
/// </summary>
public interface IFilePicker
{
    /// <summary>Выбирает файлы для новости; video — файлы видео, иначе фотографии.</summary>
    Task<IReadOnlyList<PickedFile>> PickAsync(bool video, CancellationToken cancellationToken = default);
}


/// <summary>
/// Локальное хранилище медиа: собранные файлы и учёт объёма (§5.6, §5.8).
/// Файл попадает в кэш только после проверки по SHA-256 и валидации.
/// Куски раздачи хранит рой BitTorrent, а не кэш (§4.2).
/// </summary>
public interface IMediaCache
{
    /// <summary>Сколько байт файла уже принято: из учёта, без чтения файла.</summary>
    long ReceivedBytes(string mediaId);

    /// <summary>Сохраняет собранный и проверенный файл.</summary>
    void SaveFile(string mediaId, byte[] content);

    /// <summary>Читает собранный файл; null — файла нет.</summary>
    byte[]? LoadFile(string mediaId);

    /// <summary>
    /// Путь к собранному файлу в локальном кэше; null — файла ещё нет.
    /// Нужен встроенному плееру: он читает файл прямо с диска (PL-01, PL-02).
    /// </summary>
    string? FilePath(string mediaId);

    /// <summary>
    /// Регистрирует или обновляет запись кэша: вид медиа, полный объём и полученный объём.
    /// Это основа статистики «Хранилища» (MD-11) и порядка вытеснения (MD-05).
    /// </summary>
    /// <param name="pieceLength">Длина куска раздачи: по ней кусок вырезается из собранного файла.</param>
    void Track(
        string mediaId,
        MediaKind kind,
        long totalBytes,
        long receivedBytes,
        string channelId = "",
        int pieceLength = 0);

    /// <summary>
    /// Отмечает активный просмотр или активную загрузку: такие записи не вытесняются (MD-05).
    /// </summary>
    void SetActive(string mediaId, bool active);

    /// <summary>Последнее обращение к записи — по нему определяется порядок вытеснения.</summary>
    void Touch(string mediaId);

    /// <summary>Учёт отданных байтов: в интерфейсе показывается фактический объём раздачи (MD-11).</summary>
    void AddUploaded(string mediaId, long bytes);

    /// <summary>Учёт полученных байтов: прогресс загрузки виден в «Хранилище» (MD-11).</summary>
    void AddReceived(string mediaId, long bytes);

    /// <summary>Все записи кэша: основа политики квоты и экрана «Хранилище».</summary>
    IReadOnlyList<MediaCacheEntry> ListEntries();

    /// <summary>Полное удаление записи: файл, куски и учёт (MD-05, MD-12).</summary>
    bool Remove(string mediaId);

    /// <summary>
    /// Удаляет все файлы канала: раздача прекращается, освободившееся место
    /// возвращается в квоту (MD-12, AC-11). Возвращает освобождённый объём.
    /// </summary>
    long RemoveChannel(string channelId);

    /// <summary>Суммарный объём занятого кэша, байт.</summary>
    long UsedBytes { get; }
}

/// <summary>
/// Рой BitTorrent v2 (§4.2, §8.5): раздача и приём медиаобъектов.
/// Байты идут между пирами протоколом v2, а сеть libp2p несёт только объявление
/// раздачи и адрес пира: топиком медиа больше не передаётся.
/// </summary>
public interface ITorrentSwarm
{
    /// <summary>Готов ли рой к работе: движок поднят и слушает порт.</summary>
    bool IsAvailable { get; }

    /// <summary>Адрес пира роя «ip:port»: его получают пиры из объявления раздачи.</summary>
    string ListenAddress { get; }

    /// <summary>
    /// Ставит файл в раздачу и отдаёт адрес, по которому к нему идут пиры.
    /// Движок проверяет файл по описанию раздачи: несовпадение корневых хешей
    /// означает отказ (AC-03).
    /// </summary>
    Task<TorrentSeedResult> SeedAsync(
        TorrentMetainfo metainfo,
        byte[] content,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Забирает файл из роя по подписанному описанию раздачи.
    /// Принятый файл сверяется с подписанным SHA-256, иначе он отвергается (AC-03).
    /// </summary>
    Task<TorrentFetchResult> FetchAsync(
        TorrentMetainfo metainfo,
        string? expectedSha256,
        CancellationToken cancellationToken = default);

    /// <summary>Добавляет адрес пира роя для раздачи с указанным инфохэшем.</summary>
    void AddPeer(string infohash, string address);

    /// <summary>Известен ли пир для раздачи с указанным инфохэшем.</summary>
    bool HasPeer(string infohash);

    /// <summary>
    /// Раздаётся ли сейчас файл с указанным инфохэшем: только такой раздачей
    /// узел отвечает на запрос читателя (§4.2).
    /// </summary>
    bool IsSeeding(string infohash);

    /// <summary>
    /// Останавливает раздачу или приём по инфохэшу и убирает рабочие файлы роя.
    /// Раздача прекращается, когда файл вытеснен из кэша (MD-05, MD-12).
    /// </summary>
    Task ReleaseAsync(string infohash, CancellationToken cancellationToken = default);

    /// <summary>Останавливает рой целиком: освобождает порт и рабочие файлы.</summary>
    Task StopAsync(CancellationToken cancellationToken = default);
}

/// <summary>Результат постановки файла в раздачу роя.</summary>
public sealed record TorrentSeedResult(bool Seeded, string? Error, string? Address);

/// <summary>Результат приёма файла из роя.</summary>
public sealed record TorrentFetchResult(bool Received, string? Error, byte[]? Content);


/// <summary>
/// Проверка орфографии русского языка офлайн (§6.11, SP-01, AC-12).
/// Текст не передаётся в сеть и не отправляется во внешние сервисы.
/// </summary>
public interface ISpellChecker
{
    /// <summary>Готов ли словарь: без него проверка не выполняется.</summary>
    bool IsAvailable { get; }

    /// <summary>Находит опечатки в тексте с подсказками.</summary>
    Task<IReadOnlyList<SpellIssue>> CheckAsync(string text, CancellationToken cancellationToken = default);

    /// <summary>Подсказки для одного слова.</summary>
    Task<IReadOnlyList<string>> SuggestAsync(string word, CancellationToken cancellationToken = default);
}

/// <summary>Время: системное для подписей и монотонное для receivedAt (§5.4).</summary>
public interface IClock
{
    DateTimeOffset UtcNow { get; }

    /// <summary>Монотонное время процесса, привязанное к системному в момент старта (§5.4).</summary>
    DateTimeOffset MonotonicUtcNow { get; }
}

/// <summary>
/// Транспорт синхронизации: приём и отдача событий канала (§5.5, §8.2).
/// Реализация этапа 1 — обмен через локальный файл-обменник; libp2p подключается за этим портом.
/// </summary>
public interface ISyncTransport
{
    /// <summary>Готов ли транспорт к работе (есть ли доступные пиры).</summary>
    bool IsAvailable { get; }

    /// <summary>Описание транспорта для интерфейса.</summary>
    string Description { get; }

    /// <summary>Отдаёт события подписчикам и сохраняет их для приёма другими узлами.</summary>
    Task PublishAsync(SignedEvent evt, CancellationToken cancellationToken = default);

    /// <summary>Забирает события, полученные от пиров, которых ещё нет локально.</summary>
    Task<IReadOnlyList<SignedEvent>> ReceiveAsync(CancellationToken cancellationToken = default);
}

/// <summary>Виды сетевых сообщений (§8.2).</summary>
public static class SyncMessageKinds
{
    /// <summary>Подписанное событие журнала или манифест.</summary>
    public const string Event = "event";

    /// <summary>Сводка известных идентификаторов событий — обмен сводками (§8.2, шаг 3).</summary>
    public const string Summary = "summary";

    /// <summary>Сегмент журнала: пакет событий в каноническом CBOR (§5.11).</summary>
    public const string Segment = "segment";

    /// <summary>Запрос сегмента журнала по его идентификатору (§5.11, §8.2).</summary>
    public const string SegmentRequest = "segment.request";

    /// <summary>Запрос недостающих событий, родителей или манифеста (§8.2, шаг 4).</summary>
    public const string Request = "request";

    /// <summary>Запрос манифеста канала у провайдера манифеста (§8.2, шаг 0 и шаг 4).</summary>
    public const string ManifestRequest = "manifest.request";

    /// <summary>Раздача медиа: предложения, запросы кусков и куски (§5.7, §8.5).</summary>
    public const string Media = "media";

    /// <summary>Сигналинг звонка 1:1: offer, answer и ICE-кандидаты (§5.10).</summary>
    public const string Call = "call";

    /// <summary>Зашифрованный конверт личного сообщения (§5.9, DM-02).</summary>
    public const string Direct = "dm";

    /// <summary>Подтверждение доставки личного сообщения (DM-03).</summary>
    public const string DirectAck = "dm.ack";
}

/// <summary>Зашифрованное содержимое конверта: эфемерный ключ, nonce и шифротекст.</summary>
public sealed record DirectMessageSealed(byte[] EphemeralPublicKey, byte[] Nonce, byte[] Ciphertext);

/// <summary>
/// Шифрование личных сообщений (DM-02): эфемерный X25519 отправителя и статический
/// X25519 получателя, AEAD XChaCha20-Poly1305. Собственная криптография не используется.
/// </summary>
public interface IDirectMessageCrypto
{
    /// <summary>Шифрует текст для получателя.</summary>
    DirectMessageSealed Seal(
        ReadOnlySpan<byte> plaintext,
        byte[] recipientX25519PublicKey,
        ReadOnlySpan<byte> associatedData);

    /// <summary>Расшифровывает конверт статическим ключом получателя.</summary>
    byte[] Open(
        ReadOnlySpan<byte> ciphertext,
        byte[] ephemeralPublicKey,
        byte[] nonce,
        byte[] recipientX25519SecretKey,
        ReadOnlySpan<byte> associatedData);
}

/// <summary>
/// Сообщение сети: событие, сводка или запрос (§8.2).
/// Sender — идентификатор пира-отправителя: сигналы звонка принимаются только
/// от участников диалога (CA-03).
/// </summary>
public sealed record SyncMessage(string Kind, string Channel, JsonObject Payload, string? Sender = null);

/// <summary>
/// Транспорт с полноценной сетью libp2p (§5.5): собственный узел, точки входа, подписки на топики,
/// публикация сводок и запросов недостающих данных.
/// </summary>
public interface INetworkSyncTransport : ISyncTransport
{
    /// <summary>Идентификатор узла в сети libp2p.</summary>
    string PeerId { get; }

    /// <summary>Адрес узла с идентификатором пира — точка входа для инвайтов (§8.1).</summary>
    string ListenAddress { get; }

    /// <summary>Запускает узел: прослушивание и маршрутизатор gossip (§8.2, шаг 1).</summary>
    Task StartAsync(CancellationToken cancellationToken = default);

    /// <summary>Добавляет точку входа пира: инвайт самодостаточен и несёт адреса (§8.1).</summary>
    void AddPeer(string multiaddress);

    /// <summary>
    /// Публикует сегмент журнала в DHT по его идентификатору (§5.11).
    /// Содержимое адресуется хешем, поэтому проверяется до разбора.
    /// </summary>
    Task PublishSegmentAsync(SegmentPointer pointer, byte[] content, CancellationToken cancellationToken = default);

    /// <summary>
    /// Публикует головы канала и указатели на актуальные сегменты в DHT
    /// (§5.11, §8.2, шаг 2): по ним пиры находят, что докачивать.
    /// </summary>
    Task PublishChannelHeadsAsync(ChannelHeads heads, CancellationToken cancellationToken = default);

    /// <summary>
    /// Публикует манифест канала в DHT и регистрирует устройство провайдером манифеста
    /// (§8.2, шаг 0): новый подписчик находит провайдера, а не связывается с автором напрямую.
    /// </summary>
    Task PublishManifestAsync(string channelId, byte[] content, CancellationToken cancellationToken = default);

    /// <summary>Ищет провайдеров манифеста канала в DHT (§8.2, шаг 0).</summary>
    Task<IReadOnlyList<string>> FindManifestProvidersAsync(string channelId, CancellationToken cancellationToken = default);

    /// <summary>Забирает подписанный манифест канала из DHT (§8.2, шаг 0); null — манифеста нет.</summary>
    Task<byte[]?> DownloadManifestAsync(string channelId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Ищет указатели на сегменты журнала канала в DHT (§8.2, шаг 2).
    /// Пустой список — либо указателей нет, либо сеть недоступна.
    /// </summary>
    Task<IReadOnlyList<SegmentPointer>> FindSegmentPointersAsync(string channelId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Забирает содержимое сегмента журнала из DHT по его идентификатору (§5.11).
    /// null — сегмента нет либо сеть недоступна.
    /// </summary>
    Task<byte[]?> DownloadSegmentAsync(string hash, CancellationToken cancellationToken = default);

    /// <summary>Подписывается на топики канала (§8.2, шаг 2).</summary>
    void SubscribeChannel(string channelId);

    /// <summary>Отписывается от топиков канала.</summary>
    void UnsubscribeChannel(string channelId);

    /// <summary>Подписывается на отдельный топик: личный диалог (§5.9).</summary>
    void SubscribeTopic(string topicId);

    /// <summary>Отписывается от отдельного топика.</summary>
    void UnsubscribeTopic(string topicId);

    /// <summary>Публикует сообщение в топик канала.</summary>
    Task PublishMessageAsync(SyncMessage message, CancellationToken cancellationToken = default);

    /// <summary>Забирает сообщения, полученные от пиров.</summary>
    Task<IReadOnlyList<SyncMessage>> ReceiveMessagesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Подписка на сообщения по виду: сообщения такого вида не попадают в общую очередь,
    /// а доставляются подписчику. Так сигналы звонка не забираются потоком синхронизации.
    /// </summary>
    IDisposable SubscribeMessages(string kind, Action<SyncMessage> handler);
}

/// <summary>Событие, принятое из сети: подпись и момент первого получения (§5.4).</summary>
public sealed record InboundEvent(SignedEvent Event, DateTimeOffset ReceivedAt);

/// <summary>
/// Декодированный кадр видео: BGRA, готов к отрисовке (PL-03).
/// </summary>
public sealed record DecodedVideoFrame(int Width, int Height, byte[] Bgra);

/// <summary>
/// Встроенный декодер кадров видео (PL-01): свой декодер внутри приложения,
/// без внешнего плеера, браузера и WebView.
/// </summary>
public interface IVideoFrameDecoder
{
    /// <summary>Поддерживается ли кодек: публикации используют VP9 (§5.7).</summary>
    bool Supports(string codec);

    /// <summary>Декодирует кадр в изображения.</summary>
    IReadOnlyList<DecodedVideoFrame> Decode(byte[] frame, int width, int height);
}

/// <summary>
/// Встроенный декодер звука Opus (PL-03): пакет превращается в PCM 48 кГц, стерео.
/// </summary>
public interface IAudioPacketDecoder
{
    /// <summary>Декодирует пакет Opus; при ошибке возвращает пустой массив.</summary>
    short[] Decode(byte[] packet, int sampleRate, int channels);
}

/// <summary>
/// Источник файла для встроенного плеера (PL-02): локальный кэш раздачи P2P.
/// Файл может быть неполным — тогда плеер ждёт недостающие куски.
/// </summary>
public interface IMediaPlaybackSource
{
    /// <summary>Сколько байт файла уже есть на устройстве.</summary>
    long AvailableBytes { get; }

    /// <summary>Полный объём файла; 0 — неизвестен, файл ещё качается.</summary>
    long TotalBytes { get; }

    /// <summary>Читает фрагмент файла из кэша.</summary>
    byte[] Read(long offset, int length);
}

