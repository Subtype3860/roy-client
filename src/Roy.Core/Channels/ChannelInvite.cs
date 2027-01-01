using System.Text.Json.Nodes;
using Roy.Core.Identity;
using Roy.Core.Limits;
using Roy.Core.Protocol;

namespace Roy.Core.Channels;

/// <summary>
/// Инвайт канала: `roy://join/<token>` (§8.1, CH-04). Токен самодостаточен для первого контакта:
/// содержит идентификатор канала, минимальные данные манифеста, адреса точек входа и срок действия.
/// </summary>
public sealed record ChannelInvite(
    int V,
    string Channel,
    int Epoch,
    string OwnerEd25519,
    string Name,
    string Description,
    string IdenticonSeed,
    IReadOnlyList<string> EntryPoints,
    DateTimeOffset ExpiresAt,
    bool SingleUse)
{
    public const string Scheme = "roy";
    public const string JoinPath = "join";

    /// <summary>Приглашение на подписку в канал.</summary>
    public const string KindJoin = "channel.join";

    /// <summary>Одноразовое приглашение автора (AU-03).</summary>
    public const string KindAuthor = "channel.author";

    public const int MaxTokenBytes = ProtocolLimits.MaxInviteTokenBytes;

    /// <summary>Авторское приглашение живёт 24 часа (AU-03, §8.1).</summary>
    public static readonly TimeSpan AuthorInviteLifetime = TimeSpan.FromHours(24);

    /// <summary>Вид приглашения: подписка или приглашение автора.</summary>
    public string Kind { get; init; } = KindJoin;

    /// <summary>Одноразовый идентификатор приглашения: позволяет отозвать и запретить повтор (AU-03).</summary>
    public string Nonce { get; init; } = string.Empty;

    /// <summary>
    /// Подписанное владельцем тело манифеста канала в Base64 URL-безопасном виде.
    /// Инвайт самодостаточен: получатель проверяет подпись манифеста без обращения к владельцу (§8.1).
    /// </summary>
    public string ManifestPayload { get; init; } = string.Empty;

    /// <summary>Подпись манифеста владельцем в Base64 URL-безопасном виде.</summary>
    public string ManifestSignature { get; init; } = string.Empty;

    /// <summary>Роль, выдаваемая по приглашению.</summary>
    public string Role { get; init; } = ManifestRoles.Author;

    /// <summary>Подписываемое представление инвайта.</summary>
    public JsonObject BuildPayload() => new()
    {
        ["v"] = V,
        ["kind"] = Kind,
        ["channel"] = Channel,
        ["epoch"] = Epoch,
        ["owner"] = OwnerEd25519,
        ["name"] = Name,
        ["description"] = Description,
        ["identiconSeed"] = IdenticonSeed,
        ["entryPoints"] = new JsonArray(EntryPoints.Select(p => (JsonNode?)p).ToArray()),
        ["expiresAt"] = Hashing.FormatTimestamp(ExpiresAt),
        ["singleUse"] = SingleUse,
        ["nonce"] = Nonce,
        ["role"] = Role,
        ["manifest"] = ManifestPayload,
        ["manifestSig"] = ManifestSignature,
    };

    /// <summary>
    /// Инвайт из подписанного манифеста канала: тело манифеста и его подпись включаются в токен,
    /// поэтому получатель проверяет манифест самостоятельно (CH-04, §8.1).
    /// </summary>
    public static ChannelInvite FromManifest(
        ChannelManifest manifest,
        byte[] manifestSignature,
        IReadOnlyList<string> entryPoints,
        DateTimeOffset expiresAt,
        bool singleUse,
        string kind = KindJoin,
        string nonce = "",
        string role = ManifestRoles.Author)
    {
        var payload = CanonicalJson.Serialize(manifest.BuildPayload());

        return new ChannelInvite(
            ProtocolVersion.Current,
            manifest.Channel,
            manifest.Epoch,
            manifest.Owner.Ed25519PublicKey,
            manifest.Name,
            manifest.Description,
            manifest.IdenticonSeed,
            entryPoints,
            expiresAt,
            singleUse)
        {
            Kind = kind,
            Nonce = nonce,
            Role = role,
            ManifestPayload = Hashing.Base64Url(payload),
            ManifestSignature = Hashing.Base64Url(manifestSignature),
        };
    }

    /// <summary>
    /// Восстанавливает манифест канала из тела инвайта и проверяет подпись владельца.
    /// </summary>
    public bool TryGetManifest(
        IEd25519Signer signer,
        out ChannelManifest? manifest,
        out byte[]? signature,
        out string? error)
    {
        manifest = null;
        signature = null;
        error = null;

        if (string.IsNullOrEmpty(ManifestPayload) || string.IsNullOrEmpty(ManifestSignature))
        {
            error = "Инвайт не содержит подписанного манифеста канала.";
            return false;
        }

        byte[] payloadBytes;
        byte[] signatureBytes;
        try
        {
            payloadBytes = Hashing.Base64UrlDecode(ManifestPayload);
            signatureBytes = Hashing.Base64UrlDecode(ManifestSignature);
        }
        catch (FormatException)
        {
            error = "Манифест в инвайте не декодируется.";
            return false;
        }

        var obj = JsonRead.ParseObject(payloadBytes);
        if (obj is null)
        {
            error = "Манифест в инвайте не является корректным JSON.";
            return false;
        }

        var parsed = ManifestDocument.ParsePayload(obj);
        if (parsed is null)
        {
            error = "Манифест в инвайте не соответствует типу channel.manifest.";
            return false;
        }

        if (!ManifestDocument.Verify(new SignedEvent(obj, string.Empty, signatureBytes), signer, OwnerEd25519))
        {
            error = "Подпись манифеста в инвайте неверна.";
            return false;
        }

        manifest = parsed;
        signature = signatureBytes;
        return true;
    }

    /// <summary>Полная ссылка инвайта.</summary>
    public string ToUri() => $"{Scheme}://{JoinPath}/{Token}";

    /// <summary>
    /// Токен инвайта: подпись и каноничное представление в Base64 URL-безопасном виде.
    /// Формат: &lt;payload&gt;.&lt;signature&gt;; подпись — Ed25519(domain || payload).
    /// </summary>
    public string Token { get; init; } = string.Empty;

    /// <summary>Подписывает инвайт и формирует токен.</summary>
    public ChannelInvite Sign(IEd25519Signer signer, byte[] secretKey, byte[] publicKey)
    {
        var payload = CanonicalJson.Serialize(BuildPayload());
        var signature = signer.Sign(SigningInput(payload), secretKey, publicKey);
        return this with { Token = Hashing.Base64Url(payload) + "." + Hashing.Base64Url(signature) };
    }

    /// <summary>Подписываемое представление с доменом инвайта.</summary>
    public static byte[] SigningInput(byte[] payload)
    {
        var domain = System.Text.Encoding.UTF8.GetBytes(SignatureDomain.InviteDomain);
        var buffer = new byte[domain.Length + payload.Length];
        domain.CopyTo(buffer, 0);
        payload.CopyTo(buffer.AsSpan(domain.Length));
        return buffer;
    }

    /// <summary>Разбор ссылки или токена инвайта: формат, подпись и срок проверяются при приёме.</summary>
    public static bool TryParse(string input, out ChannelInvite? invite, out string? error)
    {
        invite = null;
        error = null;

        if (string.IsNullOrWhiteSpace(input))
        {
            error = "Пустая ссылка инвайта.";
            return false;
        }

        var trimmed = input.Trim();
        var token = trimmed;

        if (trimmed.StartsWith(Scheme + "://", StringComparison.OrdinalIgnoreCase))
        {
            Uri uri;
            try
            {
                uri = new Uri(trimmed);
            }
            catch (UriFormatException)
            {
                // Ссылка не разбирается как адрес — это просто неверная ссылка (AC-13).
                error = "Ссылка инвайта не разбирается.";
                return false;
            }

            if (!string.Equals(uri.Host, JoinPath, StringComparison.OrdinalIgnoreCase))
            {
                error = "Ожидалась ссылка вида roy://join/<token>.";
                return false;
            }

            token = uri.AbsolutePath.TrimStart('/');
        }

        if (token.Length > MaxTokenBytes)
        {
            error = $"Инвайт длиннее {MaxTokenBytes} байт (§4.4).";
            return false;
        }

        var parts = token.Split('.');
        if (parts.Length != 2)
        {
            error = "Некорректный токен инвайта.";
            return false;
        }

        byte[] payload;
        byte[] signature;
        try
        {
            payload = Hashing.Base64UrlDecode(parts[0]);
            signature = Hashing.Base64UrlDecode(parts[1]);
        }
        catch (FormatException)
        {
            error = "Токен инвайта не декодируется.";
            return false;
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(payload);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            // Мусор в теле инвайта — отказ, а не падение (AC-13).
            error = "Тело инвайта не является корректным JSON.";
            return false;
        }

        if (node is not JsonObject obj)
        {
            error = "Тело инвайта должно быть объектом.";
            return false;
        }

        var channel = JsonRead.String(obj, "channel");
        if (!channel.StartsWith(ChannelId.Prefix, StringComparison.Ordinal))
        {
            error = "Инвайт не содержит корректного идентификатора канала.";
            return false;
        }

        var owner = JsonRead.String(obj, "owner");
        if (string.IsNullOrEmpty(owner))
        {
            error = "Инвайт не содержит ключа владельца канала.";
            return false;
        }

        var entryPoints = JsonRead.Strings(obj["entryPoints"] as JsonArray);

        // Срок инвайта приходит из сети: мусор в поле — отказ (AC-13).
        var expiresAtText = JsonRead.String(obj, "expiresAt");
        var expiresAt = DateTimeOffset.UnixEpoch;
        if (!string.IsNullOrEmpty(expiresAtText) && !Hashing.TryParseTimestamp(expiresAtText, out expiresAt))
        {
            error = "Срок действия инвайта не разбирается.";
            return false;
        }

        invite = new ChannelInvite(
            JsonRead.Int(obj, "v", ProtocolVersion.Current),
            channel,
            JsonRead.Int(obj, "epoch", 1),
            owner,
            JsonRead.String(obj, "name"),
            JsonRead.String(obj, "description"),
            JsonRead.String(obj, "identiconSeed"),
            entryPoints,
            expiresAt,
            JsonRead.Bool(obj, "singleUse"))
        {
            Token = token,
            Kind = JsonRead.String(obj, "kind", KindJoin),
            Nonce = JsonRead.String(obj, "nonce"),
            Role = JsonRead.String(obj, "role", ManifestRoles.Author),
            ManifestPayload = JsonRead.String(obj, "manifest"),
            ManifestSignature = JsonRead.String(obj, "manifestSig"),
        };

        return true;
    }

    /// <summary>
    /// Проверка подписи инвайта ключом владельца канала (CH-04).
    /// Проверяется и сама подпись, и соответствие подписанного тела текущему содержимому инвайта:
    /// подмена любого поля разрывает и то, и другое.
    /// </summary>
    public bool VerifySignature(IEd25519Signer signer, string ownerPublicKey)
    {
        var parts = Token.Split('.');
        if (parts.Length != 2)
        {
            return false;
        }

        byte[] publicKey;
        try
        {
            publicKey = Hashing.Base32Decode(InboundEventPolicy.StripKeyPrefix(ownerPublicKey));
        }
        catch (FormatException)
        {
            return false;
        }

        try
        {
            var payload = Hashing.Base64UrlDecode(parts[0]);
            var signature = Hashing.Base64UrlDecode(parts[1]);

            // Подписанное тело должно совпадать с текущим содержимом инвайта.
            var current = CanonicalJson.Serialize(BuildPayload());
            if (!payload.SequenceEqual(current))
            {
                return false;
            }

            return signer.Verify(signature, SigningInput(payload), publicKey);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>Просрочен ли инвайт (CH-04).</summary>
    public bool IsExpired(DateTimeOffset now) => now > ExpiresAt;
}
