namespace Roy.Core.Channels;

/// <summary>
/// Выданное одноразовое приглашение автора (AU-03): первая успешная активация привязывает
/// приглашение к устройству; повторное использование и просроченная ссылка отклоняются.
/// </summary>
public sealed record AuthorInviteGrant(
    string Nonce,
    string Channel,
    int Epoch,
    string Role,
    string IssuedBy,
    string? BoundDevice,
    bool Used,
    DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt)
{
    /// <summary>Просрочено ли приглашение.</summary>
    public bool IsExpired(DateTimeOffset now) => now > ExpiresAt;

    /// <summary>Активировано ли приглашение и к какому устройству привязано.</summary>
    public bool IsBound => Used && !string.IsNullOrEmpty(BoundDevice);
}
