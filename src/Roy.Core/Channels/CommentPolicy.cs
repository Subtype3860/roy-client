using System.Text.Json;
using System.Text.Json.Nodes;

namespace Roy.Core.Channels;

/// <summary>
/// Правила комментариев (CM-03): автор новости может закрыть комментарии.
/// Признак подписан вместе с текстом новости, поэтому запрет проверяется
/// получателем и не может быть снят по дороге.
/// </summary>
public static class CommentPolicy
{
    /// <summary>Поле подписанного события новости: разрешены ли комментарии.</summary>
    public const string AllowCommentsField = "allowComments";

    /// <summary>
    /// Разрешены ли комментарии к новости. Отсутствие поля — комментарии разрешены:
    /// новости, опубликованные до появления признака, не запрещали их явно.
    /// Значение, отличное от <c>true</c>, считается запретом: неизвестное значение
    /// не должно молча разрешать комментарии.
    /// </summary>
    public static bool AreAllowed(JsonObject? postPayload)
    {
        if (postPayload is null)
        {
            return true;
        }

        var node = postPayload[AllowCommentsField];
        if (node is null)
        {
            return true;
        }

        return node.GetValueKind() is JsonValueKind.True;
    }
}
