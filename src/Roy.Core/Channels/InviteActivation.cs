namespace Roy.Core.Channels;

/// <summary>
/// Наблюдённая активация одноразового приглашения (AU-03): первая успешная активация
/// привязывает приглашение к устройству, повторное использование и передача ссылки отклоняются.
/// </summary>
public sealed record InviteActivation(
    string Nonce,
    string Channel,
    string Device,
    DateTimeOffset ActivatedAt);
