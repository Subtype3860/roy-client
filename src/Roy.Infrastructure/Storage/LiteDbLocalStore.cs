using System.Text.Json;
using System.Text.Json.Nodes;
using LiteDB;
using Roy.Application.Abstractions;
using Roy.Application.Feed;
using Roy.Core.Channels;
using Roy.Core.Messages;
using Roy.Core.Protocol;

namespace Roy.Infrastructure.Storage;

/// <summary>
/// Локальное хранилище на LiteDB (§5.6, §7.2). Шифрование at rest на уровне коллекций — пункт PoC
/// этапа 0 (Q-10); секреты шифруются отдельно платформенным хранилищем.
/// </summary>
public sealed class LiteDbLocalStore : ILocalStore, IPeerDirectory, ICallHistoryStore, IUserWordStore, IDisposable
{
    private readonly LiteDatabase _database;

    public LiteDbLocalStore(string databasePath)
    {
        var directory = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // Собственный BsonMapper на каждый экземпляр: глобальный BsonMapper LiteDB не
        // потокобезопасен, и при параллельном создании баз типы регистрируются с гонкой.
        _database = new LiteDatabase(
            new ConnectionString
            {
                Filename = databasePath,
                Connection = ConnectionType.Direct,
            },
            new BsonMapper());

        EnsureEventIndexes();
        MigrateCommentPostIds();
    }

    private ILiteCollection<IdentityDoc> Identities => _database.GetCollection<IdentityDoc>("identity");

    private ILiteCollection<ManifestDoc> Manifests => _database.GetCollection<ManifestDoc>("manifests");

    private ILiteCollection<EventDoc> Events => _database.GetCollection<EventDoc>("events");

    private ILiteCollection<SubscriptionDoc> Subscriptions => _database.GetCollection<SubscriptionDoc>("subscriptions");

    private ILiteCollection<SettingDoc> Settings => _database.GetCollection<SettingDoc>("settings");

    /// <summary>Слова пользовательского словаря (§7.2, spell_user_dict).</summary>
    private ILiteCollection<SpellUserWordDoc> SpellUserWords => _database.GetCollection<SpellUserWordDoc>("spell_user_dict");

    private ILiteCollection<ConflictDoc> Conflicts => _database.GetCollection<ConflictDoc>("conflicts");

    private ILiteCollection<BlockDoc> Blocks => _database.GetCollection<BlockDoc>("blocks");

    private ILiteCollection<AuthorInviteDoc> AuthorInvites => _database.GetCollection<AuthorInviteDoc>("authorInvites");

    private ILiteCollection<InviteActivationDoc> InviteActivations => _database.GetCollection<InviteActivationDoc>("inviteActivations");

    /// <summary>Обложки каналов: событие channel.cover и описание раздачи (§5.11).</summary>
    private ILiteCollection<ChannelCoverDoc> ChannelCovers => _database.GetCollection<ChannelCoverDoc>("channelCovers");

    /// <summary>Каталог пиров для звонков (§8.1).</summary>
    private ILiteCollection<PeerDoc> Peers => _database.GetCollection<PeerDoc>("peers");

    /// <summary>Журнал звонков (CA-09).</summary>
    private ILiteCollection<CallHistoryDoc> CallHistory => _database.GetCollection<CallHistoryDoc>("callHistory");

    /// <summary>Локальная история личных сообщений (§5.9, DM-03).</summary>
    private ILiteCollection<DirectMessageDoc> DirectMessages => _database.GetCollection<DirectMessageDoc>("directMessages");

    /// <summary>Сегменты журнала: пакеты событий по идентификатору содержимого (§5.11).</summary>
    private ILiteCollection<SegmentDoc> Segments => _database.GetCollection<SegmentDoc>("segments");

    public Task SaveIdentityAsync(IdentityMetadata metadata, CancellationToken cancellationToken = default)
    {
        Identities.Upsert(new IdentityDoc
        {
            Id = "self",
            Fingerprint = metadata.Fingerprint,
            ChannelId = metadata.ChannelId,
            Ed25519PublicKey = metadata.Ed25519PublicKey,
            X25519PublicKey = metadata.X25519PublicKey,
            EncryptedSecret = metadata.EncryptedSecret,
        });

        return Task.CompletedTask;
    }

    public Task<IdentityMetadata?> LoadIdentityAsync(CancellationToken cancellationToken = default)
    {
        var doc = Identities.FindById("self");
        if (doc is null)
        {
            return Task.FromResult<IdentityMetadata?>(null);
        }

        return Task.FromResult<IdentityMetadata?>(new IdentityMetadata(
            doc.Fingerprint,
            doc.ChannelId,
            doc.Ed25519PublicKey,
            doc.X25519PublicKey,
            doc.EncryptedSecret));
    }

    public Task SaveManifestAsync(ChannelManifest manifest, byte[] signature, CancellationToken cancellationToken = default)
    {
        Manifests.Upsert(new ManifestDoc
        {
            Id = manifest.Channel + ":" + manifest.Epoch,
            ChannelId = manifest.Channel,
            Epoch = manifest.Epoch,
            OwnerEd25519 = manifest.Owner.Ed25519PublicKey,
            PayloadJson = CanonicalJson.SerializeToString(manifest.BuildPayload()),
            Signature = signature,
            CreatedAt = manifest.CreatedAt,
        });

        return Task.CompletedTask;
    }

    public Task<ChannelManifest?> LoadManifestAsync(string channelId, CancellationToken cancellationToken = default)
    {
        var doc = Manifests.FindAll()
            .Where(x => string.Equals(x.ChannelId, channelId, StringComparison.Ordinal))
            .OrderByDescending(x => x.Epoch)
            .FirstOrDefault();

        if (doc is null)
        {
            return Task.FromResult<ChannelManifest?>(null);
        }

        var payload = JsonNode.Parse(doc.PayloadJson)?.AsObject();
        if (payload is null)
        {
            return Task.FromResult<ChannelManifest?>(null);
        }

        var authors = new List<ManifestAuthor>();
        if (payload["authors"] is JsonArray authorArray)
        {
            foreach (var node in authorArray)
            {
                if (node is JsonObject author)
                {
                    authors.Add(new ManifestAuthor(
                        JsonRead.String(author, "ed25519"),
                        JsonRead.String(author, "x25519"),
                        JsonRead.String(author, "role", ManifestRoles.Author)));
                }
            }
        }

        var owner = payload["owner"]?.AsObject();

        // Сохранённые данные тоже могут быть повреждены: мусор в метке времени
        // не должно ронять чтение манифеста.
        var createdAt = DateTimeOffset.UnixEpoch;
        var createdAtText = JsonRead.String(payload, "createdAt");
        if (!string.IsNullOrEmpty(createdAtText))
        {
            Hashing.TryParseTimestamp(createdAtText, out createdAt);
        }

        return Task.FromResult<ChannelManifest?>(new ChannelManifest(
            JsonRead.String(payload, "channel", channelId),
            JsonRead.Int(payload, "v", ProtocolVersion.Current),
            JsonRead.Int(payload, "epoch", 1),
            new ManifestOwner(
                JsonRead.String(owner, "ed25519"),
                JsonRead.String(owner, "x25519")),
            JsonRead.String(payload, "name"),
            JsonRead.String(payload, "description"),
            JsonRead.String(payload, "identiconSeed"),
            authors,
            JsonRead.String(payload, "posting", ChannelManifest.DefaultPostingPolicy),
            createdAt));
    }

    /// <summary>Сохраняет обложку канала: событие channel.cover и описание раздачи файла.</summary>
    public Task SaveChannelCoverAsync(string channelId, string eventId, string attachmentJson, CancellationToken cancellationToken = default)
    {
        ChannelCovers.Upsert(new ChannelCoverDoc
        {
            Id = channelId,
            ChannelId = channelId,
            EventId = eventId,
            AttachmentJson = attachmentJson,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        return Task.CompletedTask;
    }

    /// <summary>Обложка канала; null — обложки нет.</summary>
    public Task<ChannelCover?> LoadChannelCoverAsync(string channelId, CancellationToken cancellationToken = default)
    {
        var doc = ChannelCovers.FindById(channelId);
        if (doc is null)
        {
            return Task.FromResult<ChannelCover?>(null);
        }

        return Task.FromResult<ChannelCover?>(new ChannelCover(
            doc.ChannelId,
            doc.EventId,
            doc.AttachmentJson,
            doc.CreatedAt));
    }

    public Task<byte[]?> LoadManifestSignatureAsync(string channelId, CancellationToken cancellationToken = default)
    {
        var doc = Manifests.FindAll()
            .Where(x => string.Equals(x.ChannelId, channelId, StringComparison.Ordinal))
            .OrderByDescending(x => x.Epoch)
            .FirstOrDefault();

        if (doc is null)
        {
            return Task.FromResult<byte[]?>(null);
        }

        return Task.FromResult<byte[]?>(doc.Signature);
    }

    /// <summary>Сохраняет сегмент журнала: сегменты неизменяемы (§5.11).</summary>
    public Task SaveSegmentAsync(string channelId, string hash, byte[] content, CancellationToken cancellationToken = default)
    {
        Segments.Upsert(new SegmentDoc
        {
            Id = hash,
            ChannelId = channelId,
            Content = content,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        return Task.CompletedTask;
    }

    /// <summary>Забирает сохранённый сегмент журнала.</summary>
    public Task<byte[]?> LoadSegmentAsync(string hash, CancellationToken cancellationToken = default)
        => Task.FromResult<byte[]?>(Segments.FindById(hash)?.Content);

    public Task SaveEventAsync(SignedEvent evt, DateTimeOffset receivedAt, CancellationToken cancellationToken = default)
    {
        var payload = evt.Payload;

        // Эквивокация: событие с уже известным id, но иным телом сохраняется как конфликтное (§5.3).
        var existing = Events.FindById(evt.Id);
        if (existing is not null)
        {
            if (!string.Equals(existing.PayloadJson, CanonicalJson.SerializeToString(payload), StringComparison.Ordinal)
                || !existing.Signature.SequenceEqual(evt.Signature))
            {
                Conflicts.Upsert(new ConflictDoc
                {
                    Id = evt.Id + ":conflict",
                    ChannelId = payload["channel"]?.GetValue<string>() ?? string.Empty,
                    EventId = evt.Id,
                    PayloadJson = CanonicalJson.SerializeToString(payload),
                    Signature = evt.Signature,
                    ReceivedAt = receivedAt,
                });
            }

            return Task.CompletedTask;
        }

        var createdAt = DateTimeOffset.UnixEpoch;
        var createdAtText = JsonRead.String(payload, "createdAt");
        if (!string.IsNullOrEmpty(createdAtText))
        {
            Hashing.TryParseTimestamp(createdAtText, out createdAt);
        }

        Events.Upsert(new EventDoc
        {
            Id = evt.Id,
            ChannelId = JsonRead.String(payload, "channel"),
            Type = JsonRead.String(payload, "type"),
            Author = JsonRead.String(payload, "author"),
            Epoch = JsonRead.Int(payload, "epoch"),
            Lamport = JsonRead.Long(payload, "lamport"),
            CreatedAt = createdAt,
            ReceivedAt = receivedAt,
            PayloadJson = CanonicalJson.SerializeToString(payload),
            Signature = evt.Signature,
            Archived = false,
            PostId = JsonRead.String(payload, "postId"),
        });

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<StoredEvent>> LoadEventsAsync(string channelId, CancellationToken cancellationToken = default)
    {
        var result = new List<StoredEvent>();
        var events = Events.FindAll()
            .Where(x => string.Equals(x.ChannelId, channelId, StringComparison.Ordinal))
            .ToList();

        foreach (var doc in events)
        {
            var stored = ToStoredEvent(doc);
            if (stored is not null)
            {
                result.Add(stored);
            }
        }

        return Task.FromResult<IReadOnlyList<StoredEvent>>(result);
    }

    /// <summary>
    /// Страница новостей канала: посты по времени убывания (FE-06). Запрос идёт
    /// по индексам базы, поэтому страница стоит столько же, сколько и один пост.
    /// </summary>
    public Task<IReadOnlyList<StoredEvent>> LoadPostEventsPageAsync(
        string channelId,
        FeedPosition? before,
        int limit,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
        {
            return Task.FromResult<IReadOnlyList<StoredEvent>>([]);
        }

        var result = new List<StoredEvent>();

        // Посты не новее курсора: диапазон по индексу времени ведёт прямо к
        // нужному месту, поэтому стоимость страницы не зависит от глубины
        // ленты (FE-06).
        var query = before is null
            ? PageQuery(channelId, null)
            : PageQuery(channelId, Query.LTE("CreatedAt", before.CreatedAt.UtcDateTime));

        var skip = 0;
        var boundaryPassed = before is null;

        while (result.Count < limit)
        {
            var docs = Events.Find(query, skip, limit + 1).ToList();
            if (docs.Count == 0)
            {
                break;
            }

            var start = 0;

            if (!boundaryPassed)
            {
                // Курсорный пост — граница страницы: берём то, что идёт после
                // него. Посты с одинаковой меткой времени стоят рядом, поэтому
                // граница ищется по идентификатору (FE-06).
                var index = docs.FindIndex(x =>
                    string.Equals(x.Id, before!.EventId, StringComparison.Ordinal));

                if (index < 0)
                {
                    // Курсорный пост не попал в окно: окно узкое, идём ниже.
                    skip += docs.Count;
                    continue;
                }

                start = index + 1;
                boundaryPassed = true;
            }

            for (var position = start; position < docs.Count && result.Count < limit; position++)
            {
                AddStored(result, docs[position]);
            }

            if (result.Count >= limit)
            {
                break;
            }

            // Страница не добрана: следующая порция идёт ниже окна.
            skip += docs.Count;
        }

        return Task.FromResult<IReadOnlyList<StoredEvent>>(result);
    }

    /// <summary>
    /// Запрос страницы ленты: посты канала по времени убывания. Диапазон по
    /// времени выбирается индексом, поэтому страница стоит одинаково на любой
    /// глубине ленты (FE-06).
    /// </summary>
    private static Query PageQuery(string channelId, BsonExpression? range)
    {
        var query = new Query
        {
            OrderBy = BsonExpression.Create("$.CreatedAt"),
            Order = -1,
        };
        query.Where.Add(Query.EQ("ChannelId", channelId));
        query.Where.Add(Query.EQ("Type", EventTypes.PostCreate));
        query.Where.Add(Query.EQ("Archived", false));

        if (range is not null)
        {
            query.Where.Add(range);
        }

        return query;
    }

    /// <summary>Добавляет событие в страницу: повреждённая запись пропускается.</summary>
    private static void AddStored(List<StoredEvent> result, EventDoc doc)
    {
        var stored = ToStoredEvent(doc);
        if (stored is not null)
        {
            result.Add(stored);
        }
    }

    /// <summary>Сколько комментариев у новости: счётчик по индексу (CM-01, FE-02).</summary>
    public Task<int> CountCommentsAsync(
        string channelId,
        string postId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(postId))
        {
            return Task.FromResult(0);
        }

        // Счётчик идёт по индексу postId: запрос «канал + тип + пост» через
        // выражение перебирал коллекцию событий целиком и стоил сотни
        // миллисекунд на пост (CM-01, FE-02).
        var query = new Query();
        query.Where.Add(Query.EQ("PostId", postId));
        query.Where.Add(Query.EQ("Type", EventTypes.PostComment));
        query.Where.Add(Query.EQ("ChannelId", channelId));
        query.Where.Add(Query.EQ("Archived", false));

        return Task.FromResult(Events.Count(query));
    }

    /// <summary>Событие базы в подписанное событие: null — запись повреждена.</summary>
    private static StoredEvent? ToStoredEvent(EventDoc doc)
    {
        var payload = JsonNode.Parse(doc.PayloadJson)?.AsObject();
        if (payload is null)
        {
            return null;
        }

        return new StoredEvent(
            new SignedEvent(payload, doc.Id, doc.Signature),
            doc.ReceivedAt,
            doc.Archived);
    }

    /// <summary>
    /// Индексы событий: постраничная загрузка ленты и счётчики комментариев (FE-06).
    /// </summary>
    private void EnsureEventIndexes()
    {
        Events.EnsureIndex(x => x.ChannelId);
        Events.EnsureIndex(x => x.Type);
        Events.EnsureIndex(x => x.CreatedAt);
        Events.EnsureIndex(x => x.PostId);

        // Составной индекс страницы ленты (FE-06).
        Events.EnsureIndex("feed", x => new { x.ChannelId, x.Type, x.Archived, x.CreatedAt });
    }

    /// <summary>
    /// Комментарии, сохранённые до появления поля, восстанавливают новость из
    /// подписанного события: счётчик не должен обнуляться после обновления (FE-02).
    /// </summary>
    private void MigrateCommentPostIds()
    {
        var stale = Events.FindAll()
            .Where(x => x.Type == EventTypes.PostComment && x.PostId == string.Empty)
            .ToList();

        foreach (var doc in stale)
        {
            var payload = JsonNode.Parse(doc.PayloadJson)?.AsObject();
            var postId = payload is null ? string.Empty : JsonRead.String(payload, "postId");
            if (string.IsNullOrEmpty(postId))
            {
                continue;
            }

            doc.PostId = postId;
            Events.Update(doc);
        }
    }

    /// <summary>
    /// Головы канала: события, на которые не ссылается ни одно другое событие канала (§5.11).
    /// Архивные события головами не считаются: они не показываются в ленте.
    /// </summary>
    public Task<IReadOnlyList<string>> LoadChannelHeadsAsync(string channelId, CancellationToken cancellationToken = default)
    {
        var parents = new HashSet<string>(StringComparer.Ordinal);
        var ids = new List<(string Id, DateTimeOffset CreatedAt)>();

        foreach (var doc in Events.FindAll()
            .Where(x => string.Equals(x.ChannelId, channelId, StringComparison.Ordinal)))
        {
            if (doc.Archived)
            {
                continue;
            }

            ids.Add((doc.Id, doc.CreatedAt));

            var payload = JsonNode.Parse(doc.PayloadJson)?.AsObject();
            if (payload?["parents"] is not JsonArray array)
            {
                continue;
            }

            foreach (var node in array)
            {
                var parent = node?.GetValue<string>();
                if (!string.IsNullOrEmpty(parent))
                {
                    parents.Add(parent);
                }
            }
        }

        // Головы отдаются от свежих к старым: при ограничении parents[] (§4.4)
        // в родители попадают именно последние головы журнала.
        return Task.FromResult<IReadOnlyList<string>>(ids
            .Where(x => !parents.Contains(x.Id))
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id, StringComparer.Ordinal)
            .Select(x => x.Id)
            .ToArray());
    }

    public Task<IReadOnlyList<string>> LoadSubscribedChannelsAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<string>>(Subscriptions.FindAll().Select(x => x.ChannelId).ToArray());

    public Task SubscribeAsync(string channelId, CancellationToken cancellationToken = default)
    {
        Subscriptions.Upsert(new SubscriptionDoc
        {
            Id = channelId,
            ChannelId = channelId,
            AddedAt = DateTimeOffset.UtcNow,
        });

        return Task.CompletedTask;
    }

    public Task UnsubscribeAsync(string channelId, CancellationToken cancellationToken = default)
    {
        Subscriptions.Delete(channelId);
        return Task.CompletedTask;
    }

    public Task<StoredEvent?> LoadEventAsync(string eventId, CancellationToken cancellationToken = default)
    {
        var doc = Events.FindById(eventId);
        if (doc is null)
        {
            return Task.FromResult<StoredEvent?>(null);
        }

        var payload = JsonNode.Parse(doc.PayloadJson)?.AsObject();
        if (payload is null)
        {
            return Task.FromResult<StoredEvent?>(null);
        }

        return Task.FromResult<StoredEvent?>(new StoredEvent(
            new SignedEvent(payload, doc.Id, doc.Signature),
            doc.ReceivedAt,
            doc.Archived));
    }

    /// <summary>
    /// Удаляет комментарии к новости: автор закрыл комментарии (CM-03).
    /// Комментарии лежат в общей коллекции событий, поэтому снимаются с публикации
    /// только те из них, что ссылаются на указанную новость.
    /// </summary>
    public Task DeleteCommentsAsync(string channelId, string postId, CancellationToken cancellationToken = default)
    {
        var comments = Events.FindAll()
            .Where(doc => string.Equals(doc.ChannelId, channelId, StringComparison.Ordinal)
                && string.Equals(doc.Type, EventTypes.PostComment, StringComparison.Ordinal))
            .ToList();

        foreach (var doc in comments)
        {
            var payload = JsonNode.Parse(doc.PayloadJson)?.AsObject();
            if (payload is null)
            {
                continue;
            }

            if (!string.Equals(payload["postId"]?.GetValue<string>(), postId, StringComparison.Ordinal))
            {
                continue;
            }

            Events.Delete(doc.Id);
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> LoadParentIdsAsync(
        string channelId,
        string eventId,
        CancellationToken cancellationToken = default)
    {
        var doc = Events.FindById(eventId);
        if (doc is null)
        {
            return Task.FromResult<IReadOnlyList<string>>([]);
        }

        var payload = JsonNode.Parse(doc.PayloadJson)?.AsObject();
        var parents = new List<string>();
        if (payload?["parents"] is JsonArray array)
        {
            foreach (var node in array)
            {
                if (node is null)
                {
                    continue;
                }

                parents.Add(node.GetValue<string>());
            }
        }

        return Task.FromResult<IReadOnlyList<string>>(parents);
    }

    public Task ArchiveAuthorEventsAsync(string channelId, string author, CancellationToken cancellationToken = default)
    {
        // Ранее сохранённые записи исключённого автора помечаются как архив (AU-05).
        var docs = Events.FindAll()
            .Where(x => string.Equals(x.ChannelId, channelId, StringComparison.Ordinal)
                        && string.Equals(x.Author, author, StringComparison.Ordinal))
            .ToList();

        foreach (var doc in docs)
        {
            doc.Archived = true;
            Events.Update(doc);
        }

        return Task.CompletedTask;
    }

    public Task<StoredEvent?> LoadForkCandidateAsync(
        string channelId,
        string author,
        long lamport,
        CancellationToken cancellationToken = default)
    {
        // Второе событие того же автора с тем же счётчиком lamport, но другим id —
        // признак двух активных копий ключа (§5.4, ID-05).
        var doc = Events.FindAll()
            .Where(x => string.Equals(x.ChannelId, channelId, StringComparison.Ordinal)
                        && string.Equals(x.Author, author, StringComparison.Ordinal)
                        && x.Lamport == lamport)
            .FirstOrDefault();

        if (doc is null)
        {
            return Task.FromResult<StoredEvent?>(null);
        }

        var payload = JsonNode.Parse(doc.PayloadJson)?.AsObject();
        if (payload is null)
        {
            return Task.FromResult<StoredEvent?>(null);
        }

        return Task.FromResult<StoredEvent?>(new StoredEvent(
            new SignedEvent(payload, doc.Id, doc.Signature),
            doc.ReceivedAt,
            doc.Archived));
    }

    public Task<long> NextLamportAsync(string channelId, CancellationToken cancellationToken = default)
    {
        // Фильтрация выполняется в памяти: выражения LiteDB с замыканием на внешнюю
        // переменную разрешаются некорректно и роняют запрос.
        // Выборка материализуется сразу: ленивое перечисление LiteDB не переживает
        // параллельное изменение коллекции.
        var events = Events.FindAll().ToList();

        long max = 0;
        foreach (var doc in events)
        {
            if (string.Equals(doc.ChannelId, channelId, StringComparison.Ordinal) && doc.Lamport > max)
            {
                max = doc.Lamport;
            }
        }

        return Task.FromResult(max + 1);
    }

    public Task SetSettingAsync(string key, string value, CancellationToken cancellationToken = default)
    {
        Settings.Upsert(new SettingDoc { Id = key, Value = value });
        return Task.CompletedTask;
    }

    public Task<string?> GetSettingAsync(string key, CancellationToken cancellationToken = default)
        => Task.FromResult(Settings.FindById(key)?.Value);

    /// <summary>Сохраняет слово пользовательского словаря (§7.2).</summary>
    public Task SaveUserWordAsync(string word, CancellationToken cancellationToken = default)
    {
        SpellUserWords.Upsert(new SpellUserWordDoc
        {
            Id = word.ToLowerInvariant(),
            Word = word.ToLowerInvariant(),
        });

        return Task.CompletedTask;
    }

    /// <summary>Убирает слово из пользовательского словаря (§7.2).</summary>
    public Task RemoveUserWordAsync(string word, CancellationToken cancellationToken = default)
    {
        SpellUserWords.Delete(word.ToLowerInvariant());
        return Task.CompletedTask;
    }

    /// <summary>Слова пользовательского словаря (§7.2).</summary>
    public Task<IReadOnlyList<string>> LoadUserWordsAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<string>>(
            SpellUserWords.FindAll()
                .Select(doc => doc.Word)
                .OrderBy(word => word, StringComparer.OrdinalIgnoreCase)
                .ToArray());

    public Task SaveBlockAsync(ChannelBlock block, CancellationToken cancellationToken = default)
    {
        Blocks.Upsert(new BlockDoc
        {
            Id = block.Kind + ":" + block.Target,
            Kind = block.Kind,
            Target = block.Target,
            BlockedAt = block.BlockedAt,
        });

        return Task.CompletedTask;
    }

    public Task RemoveBlockAsync(string kind, string target, CancellationToken cancellationToken = default)
    {
        Blocks.Delete(kind + ":" + target);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ChannelBlock>> LoadBlocksAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<ChannelBlock>>(
            Blocks.FindAll()
                .Select(x => new ChannelBlock(x.Kind, x.Target, x.BlockedAt))
                .ToArray());

    public Task SaveAuthorInviteAsync(AuthorInviteGrant grant, CancellationToken cancellationToken = default)
    {
        AuthorInvites.Upsert(new AuthorInviteDoc
        {
            Id = grant.Nonce,
            Nonce = grant.Nonce,
            ChannelId = grant.Channel,
            Epoch = grant.Epoch,
            Role = grant.Role,
            IssuedBy = grant.IssuedBy,
            BoundDevice = grant.BoundDevice ?? string.Empty,
            Used = grant.Used,
            IssuedAt = grant.IssuedAt,
            ExpiresAt = grant.ExpiresAt,
        });

        return Task.CompletedTask;
    }

    public Task<AuthorInviteGrant?> LoadAuthorInviteAsync(string nonce, CancellationToken cancellationToken = default)
    {
        var doc = AuthorInvites.FindById(nonce);
        if (doc is null)
        {
            return Task.FromResult<AuthorInviteGrant?>(null);
        }

        return Task.FromResult<AuthorInviteGrant?>(new AuthorInviteGrant(
            doc.Nonce,
            doc.ChannelId,
            doc.Epoch,
            doc.Role,
            doc.IssuedBy,
            string.IsNullOrEmpty(doc.BoundDevice) ? null : doc.BoundDevice,
            doc.Used,
            doc.IssuedAt,
            doc.ExpiresAt));
    }

    public Task UpdateAuthorInviteAsync(AuthorInviteGrant grant, CancellationToken cancellationToken = default)
        => SaveAuthorInviteAsync(grant, cancellationToken);

    public Task SaveInviteActivationAsync(InviteActivation activation, CancellationToken cancellationToken = default)
    {
        InviteActivations.Upsert(new InviteActivationDoc
        {
            Id = activation.Channel + ":" + activation.Nonce,
            Nonce = activation.Nonce,
            ChannelId = activation.Channel,
            Device = activation.Device,
            ActivatedAt = activation.ActivatedAt,
        });

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<InviteActivation>> LoadInviteActivationsAsync(string channelId, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<InviteActivation>>(
            InviteActivations.FindAll()
                .Where(x => string.Equals(x.ChannelId, channelId, StringComparison.Ordinal))
                .Select(x => new InviteActivation(x.Nonce, x.ChannelId, x.Device, x.ActivatedAt))
                .ToArray());

    /// <summary>Сохраняет запись личного сообщения в локальную историю (DM-03).</summary>
    public Task SaveDirectMessageAsync(DirectMessageRecord record, CancellationToken cancellationToken = default)
    {
        DirectMessages.Upsert(new DirectMessageDoc
        {
            Id = record.Id,
            PeerEd25519Key = record.PeerEd25519Key,
            PeerX25519Key = record.PeerX25519Key,
            ChannelId = record.ChannelId,
            Outgoing = record.Outgoing,
            Text = record.Text,
            Status = record.Status.ToString(),
            CreatedAt = record.CreatedAt,
            DeliveredAt = record.DeliveredAt,
        });

        return Task.CompletedTask;
    }

    /// <summary>
    /// История личных сообщений: по собеседнику либо вся, если ключ пустой (очередь отправки).
    /// </summary>
    public Task<IReadOnlyList<DirectMessageRecord>> LoadDirectMessagesAsync(
        string peerEd25519Key,
        CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<DirectMessageRecord>>(
            DirectMessages.FindAll()
                .Where(x => string.IsNullOrEmpty(peerEd25519Key)
                            || string.Equals(x.PeerEd25519Key, peerEd25519Key, StringComparison.Ordinal))
                .OrderBy(x => x.CreatedAt)
                .Select(x => new DirectMessageRecord(
                    x.Id,
                    x.PeerEd25519Key,
                    x.PeerX25519Key,
                    x.ChannelId,
                    x.Outgoing,
                    x.Text,
                    Enum.TryParse<DirectMessageStatus>(x.Status, out var status) ? status : DirectMessageStatus.Sent,
                    x.CreatedAt,
                    x.DeliveredAt))
                .ToArray());

    /// <summary>Обновляет статус личного сообщения: «отправлено», «доставлено», «ошибка» (DM-03).</summary>
    public Task UpdateDirectMessageStatusAsync(
        string id,
        DirectMessageStatus status,
        DateTimeOffset? deliveredAt,
        CancellationToken cancellationToken = default)
    {
        var doc = DirectMessages.FindById(id);
        if (doc is not null)
        {
            doc.Status = status.ToString();
            doc.DeliveredAt = deliveredAt ?? doc.DeliveredAt;
            DirectMessages.Update(doc);
        }

        return Task.CompletedTask;
    }

    /// <summary>Сохраняет пира в каталоге звонков.</summary>
    public Task SavePeerAsync(CallPeerInfo peer, CancellationToken cancellationToken = default)
    {
        Peers.Upsert(new PeerDoc
        {
            Id = peer.PeerId,
            PeerId = peer.PeerId,
            Name = peer.Name,
            Role = peer.Role,
            Multiaddress = peer.Multiaddress,
            UpdatedAt = peer.UpdatedAt,
        });

        return Task.CompletedTask;
    }

    /// <summary>Известные пиры: свежие — первыми.</summary>
    public Task<IReadOnlyList<CallPeerInfo>> ListPeersAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<CallPeerInfo>>(
            Peers.FindAll()
                .OrderByDescending(x => x.UpdatedAt)
                .Select(x => new CallPeerInfo(x.PeerId, x.Name, x.Role, x.Multiaddress, x.UpdatedAt))
                .ToArray());

    /// <summary>Удаляет пира из каталога.</summary>
    public Task RemovePeerAsync(string peerId, CancellationToken cancellationToken = default)
    {
        Peers.Delete(peerId);
        return Task.CompletedTask;
    }

    /// <summary>Добавляет запись в журнал звонков (CA-09).</summary>
    public Task AddAsync(CallHistoryEntry entry, CancellationToken cancellationToken = default)
    {
        CallHistory.Upsert(new CallHistoryDoc
        {
            Id = entry.CallId,
            CallId = entry.CallId,
            Outgoing = entry.Outgoing,
            Media = entry.Media,
            DurationSeconds = entry.DurationSeconds,
            Status = entry.Status,
            PeerName = entry.PeerName,
            StartedAt = entry.StartedAt,
        });

        return Task.CompletedTask;
    }

    /// <summary>Записи журнала звонков: свежие — первыми.</summary>
    public Task<IReadOnlyList<CallHistoryEntry>> ListAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<CallHistoryEntry>>(
            CallHistory.FindAll()
                .OrderByDescending(x => x.StartedAt)
                .Take(200)
                .Select(x => new CallHistoryEntry(
                    x.CallId,
                    x.Outgoing,
                    x.Media,
                    x.DurationSeconds,
                    x.Status,
                    x.PeerName,
                    x.StartedAt))
                .ToArray());

    public void Dispose() => _database.Dispose();

    private sealed class IdentityDoc
    {
        public string Id { get; set; } = "self";

        public string Fingerprint { get; set; } = string.Empty;

        public string ChannelId { get; set; } = string.Empty;

        public string Ed25519PublicKey { get; set; } = string.Empty;

        public string X25519PublicKey { get; set; } = string.Empty;

        public byte[] EncryptedSecret { get; set; } = [];
    }

    private sealed class ChannelCoverDoc
    {
        public string Id { get; set; } = string.Empty;

        public string ChannelId { get; set; } = string.Empty;

        public string EventId { get; set; } = string.Empty;

        public string AttachmentJson { get; set; } = string.Empty;

        public DateTimeOffset CreatedAt { get; set; }
    }

    private sealed class ManifestDoc
    {
        public string Id { get; set; } = string.Empty;

        public string ChannelId { get; set; } = string.Empty;

        public int Epoch { get; set; }

        public string OwnerEd25519 { get; set; } = string.Empty;

        public string PayloadJson { get; set; } = string.Empty;

        public byte[] Signature { get; set; } = [];

        public DateTimeOffset CreatedAt { get; set; }
    }

    private sealed class EventDoc
    {
        public string Id { get; set; } = string.Empty;

        public string ChannelId { get; set; } = string.Empty;

        public string Type { get; set; } = string.Empty;

        public string Author { get; set; } = string.Empty;

        public int Epoch { get; set; }

        public long Lamport { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        public DateTimeOffset ReceivedAt { get; set; }

        public string PayloadJson { get; set; } = string.Empty;

        public byte[] Signature { get; set; } = [];

        /// <summary>Архивная запись исключённого автора (AU-05).</summary>
        public bool Archived { get; set; }

        /// <summary>
        /// Новость, к которой относится комментарий (CM-01). Хранится отдельным
        /// полем, чтобы счётчик комментариев считался по индексу, а не перебором
        /// всех событий канала (FE-02, FE-06).
        /// </summary>
        public string PostId { get; set; } = string.Empty;
    }

    private sealed class SubscriptionDoc
    {
        public string Id { get; set; } = string.Empty;

        public string ChannelId { get; set; } = string.Empty;

        public DateTimeOffset AddedAt { get; set; }
    }

    private sealed class SettingDoc
    {
        public string Id { get; set; } = string.Empty;

        public string Value { get; set; } = string.Empty;
    }

    /// <summary>Слово пользовательского словаря: имена и термины, которые не опечатки.</summary>
    private sealed class SpellUserWordDoc
    {
        public string Id { get; set; } = string.Empty;

        public string Word { get; set; } = string.Empty;
    }

    /// <summary>Конфликтное событие: тот же id, иное тело или иная подпись (§5.3).</summary>
    private sealed class ConflictDoc
    {
        public string Id { get; set; } = string.Empty;

        public string ChannelId { get; set; } = string.Empty;

        public string EventId { get; set; } = string.Empty;

        public string PayloadJson { get; set; } = string.Empty;

        public byte[] Signature { get; set; } = [];

        public DateTimeOffset ReceivedAt { get; set; }
    }

    private sealed class BlockDoc
    {
        public string Id { get; set; } = string.Empty;

        public string Kind { get; set; } = string.Empty;

        public string Target { get; set; } = string.Empty;

        public DateTimeOffset BlockedAt { get; set; }
    }

    private sealed class AuthorInviteDoc
    {
        public string Id { get; set; } = string.Empty;

        public string Nonce { get; set; } = string.Empty;

        public string ChannelId { get; set; } = string.Empty;

        public int Epoch { get; set; }

        public string Role { get; set; } = string.Empty;

        public string IssuedBy { get; set; } = string.Empty;

        public string BoundDevice { get; set; } = string.Empty;

        public bool Used { get; set; }

        public DateTimeOffset IssuedAt { get; set; }

        public DateTimeOffset ExpiresAt { get; set; }
    }

    /// <summary>Пир в каталоге звонков.</summary>
    private sealed class PeerDoc
    {
        public string Id { get; set; } = string.Empty;

        public string PeerId { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public string Role { get; set; } = string.Empty;

        public string Multiaddress { get; set; } = string.Empty;

        public DateTimeOffset UpdatedAt { get; set; }
    }

    /// <summary>Сегмент журнала: содержимое по идентификатору (§5.11).</summary>
    private sealed class SegmentDoc
    {
        public string Id { get; set; } = string.Empty;

        public string ChannelId { get; set; } = string.Empty;

        public byte[] Content { get; set; } = [];

        public DateTimeOffset CreatedAt { get; set; }
    }

    /// <summary>Запись журнала звонков (CA-09).</summary>
    private sealed class CallHistoryDoc
    {
        public string Id { get; set; } = string.Empty;

        public string CallId { get; set; } = string.Empty;

        public bool Outgoing { get; set; }

        public string Media { get; set; } = string.Empty;

        public int DurationSeconds { get; set; }

        public string Status { get; set; } = string.Empty;

        public string PeerName { get; set; } = string.Empty;

        public DateTimeOffset StartedAt { get; set; }
    }

    private sealed class InviteActivationDoc
    {
        public string Id { get; set; } = string.Empty;

        public string Nonce { get; set; } = string.Empty;

        public string ChannelId { get; set; } = string.Empty;

        public string Device { get; set; } = string.Empty;

        public DateTimeOffset ActivatedAt { get; set; }
    }

    /// <summary>Запись локальной истории личных сообщений (§5.9, DM-03).</summary>
    private sealed class DirectMessageDoc
    {
        public string Id { get; set; } = string.Empty;

        public string PeerEd25519Key { get; set; } = string.Empty;

        public string PeerX25519Key { get; set; } = string.Empty;

        public string ChannelId { get; set; } = string.Empty;

        public bool Outgoing { get; set; }

        public string Text { get; set; } = string.Empty;

        public string Status { get; set; } = string.Empty;

        public DateTimeOffset CreatedAt { get; set; }

        public DateTimeOffset? DeliveredAt { get; set; }
    }
}
