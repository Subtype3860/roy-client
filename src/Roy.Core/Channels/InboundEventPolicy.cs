using System.Text.Json.Nodes;
using Roy.Core.Limits;
using Roy.Core.Protocol;

namespace Roy.Core.Channels;

/// <summary>Решение по принятому извне событию (§5.3, §5.4, AU-04, AU-05).</summary>
public enum InboundDecision
{
    /// <summary>Событие принято и отображается.</summary>
    Accepted,

    /// <summary>Событие принято и сохранено, но не отображается: неизвестный тип (§5.11).</summary>
    AcceptedNotDisplayed,

    /// <summary>Событие с тем же id, но иным телом — эквивокация (§5.3).</summary>
    Conflict,

    /// <summary>
    /// Второе событие того же автора с тем же счётчиком lamport, но другим id —
    /// признак двух активных копий ключа (§5.4, ID-05).
    /// </summary>
    ConflictFork,

    /// <summary>Отклонено: подпись неверна.</summary>
    RejectedBadSignature,

    /// <summary>Отклонено: автор не входит в состав авторов манифеста.</summary>
    RejectedUnknownAuthor,

    /// <summary>Отклонено: автор исключён из состава авторов текущей эпохи (AU-05).</summary>
    RejectedExcludedAuthor,

    /// <summary>Отклонено: эпоха события не соответствует манифесту (AU-04).</summary>
    RejectedEpochMismatch,

    /// <summary>Отклонено: версия протокола выше поддерживаемой (§5.11).</summary>
    RejectedVersionTooNew,

    /// <summary>Отклонено: превышены лимиты §4.4.</summary>
    RejectedLimits,

    /// <summary>Отклонено: цикл в parents[] (§5.11).</summary>
    RejectedCycle,
}

/// <summary>Правила приёма чужих событий: подпись, автор, роль, эпоха и лимиты.</summary>
public static class InboundEventPolicy
{
    /// <summary>
    /// Проверяет событие перед сохранением. Манифест — последний доверенный манифест канала.
    /// Ключ автора берётся из состава авторов манифеста: событие подписано личным ключом автора.
    /// </summary>
    public static InboundDecision Evaluate(
        SignedEvent evt,
        ChannelManifest? manifest,
        IEd25519Signer signer,
        bool isKnownEvent,
        bool hasEquivocation,
        bool hasCycle)
    {
        if (hasEquivocation)
        {
            return InboundDecision.Conflict;
        }

        if (hasCycle)
        {
            return InboundDecision.RejectedCycle;
        }

        var signedBytes = evt.SignedBytes;
        if (signedBytes.Length > ProtocolLimits.MaxSignedEventBytes)
        {
            return InboundDecision.RejectedLimits;
        }

        var payloadBytes = CanonicalJson.Serialize(evt.Payload["body"] ?? evt.Payload);
        if (payloadBytes.Length > ProtocolLimits.MaxEventPayloadBytes)
        {
            return InboundDecision.RejectedLimits;
        }

        // Число родителей ограничено протоколом: больше 64 ссылок — отказ (§4.4).
        if (evt.Payload["parents"] is JsonArray parents
            && parents.Count > ProtocolLimits.MaxParents)
        {
            return InboundDecision.RejectedLimits;
        }

        var version = evt.Payload["v"]?.GetValue<int>() ?? 0;
        if (version > ProtocolVersion.Current)
        {
            return InboundDecision.RejectedVersionTooNew;
        }

        // Без манифеста канала состав авторов неизвестен: событие принять нельзя (AU-04).
        if (manifest is null)
        {
            return InboundDecision.RejectedUnknownAuthor;
        }

        var author = evt.Author;
        var authorEntry = manifest.Authors
            .FirstOrDefault(a => string.Equals(a.Ed25519PublicKey, author, StringComparison.Ordinal));

        if (authorEntry is null)
        {
            return InboundDecision.RejectedUnknownAuthor;
        }

        // Эпоха события должна совпадать с эпохой доверенного манифеста (AU-04).
        if (evt.Epoch != manifest.Epoch)
        {
            return InboundDecision.RejectedEpochMismatch;
        }

        byte[] publicKey;
        try
        {
            publicKey = Hashing.Base32Decode(StripKeyPrefix(authorEntry.Ed25519PublicKey));
        }
        catch (FormatException)
        {
            return InboundDecision.RejectedUnknownAuthor;
        }

        if (!EventSigning.Verify(evt, signer, publicKey))
        {
            return InboundDecision.RejectedBadSignature;
        }

        return EventTypes.IsKnown(evt.Type)
            ? InboundDecision.Accepted
            : InboundDecision.AcceptedNotDisplayed;
    }

    /// <summary>Отсекает префикс «ed25519:» перед декодированием Base32.</summary>
    internal static string StripKeyPrefix(string key)
        => key.StartsWith("ed25519:", StringComparison.Ordinal) ? key["ed25519:".Length..] : key;
}

/// <summary>
/// Определяет, исключён ли автор из состава авторов текущей эпохи (AU-05):
/// после новой эпохи клиент перестаёт принимать новые события исключённого автора.
/// </summary>
public static class AuthorExclusion
{
    public static bool IsExcluded(ChannelManifest current, ChannelManifest? previous, string author)
    {
        if (current is null || previous is null)
        {
            return false;
        }

        if (current.Epoch <= previous.Epoch)
        {
            return false;
        }

        var stillAuthor = current.Authors
            .Any(a => string.Equals(a.Ed25519PublicKey, author, StringComparison.Ordinal));

        if (stillAuthor)
        {
            return false;
        }

        return previous.Authors
            .Any(a => string.Equals(a.Ed25519PublicKey, author, StringComparison.Ordinal));
    }
}
