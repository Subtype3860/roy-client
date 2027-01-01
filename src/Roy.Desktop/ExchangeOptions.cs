namespace Roy.Desktop;

/// <summary>
/// Роль в сквозном прогоне обмена между двумя экземплярами приложения.
/// </summary>
internal enum ExchangeRole
{
    /// <summary>Автор: владелец канала, публикует новости и ждёт ответы.</summary>
    Author,

    /// <summary>Читатель: подписчик канала, получает ленту и отвечает.</summary>
    Reader,
}

/// <summary>
/// Параметры headless-прогона обмена между двумя экземплярами приложения
/// (AC-02, AC-03, AC-07, AC-09, AC-11): лента, комментарии, личные сообщения и медиа.
/// </summary>
internal sealed record ExchangeOptions(
    ExchangeRole Role,
    string ExchangeDirectory,
    string? ReportPath,
    int TimeoutSeconds,
    string AdvertisedHost)
{
    /// <summary>Имя файла с приглашением в канал: его пишет автор.</summary>
    public const string InviteFileName = "exchange-invite.txt";

    /// <summary>Имя файла с адресом читателя: его пишет читатель.</summary>
    public const string PeerFileName = "exchange-peer.txt";

    /// <summary>
    /// Имя файла с блоком публичного ключа читателя: его пишет читатель.
    /// Блок несёт и отпечаток Ed25519, и ключ X25519 — без ключа переписку не зашифровать (DM-02).
    /// </summary>
    public const string PeerKeyFileName = "exchange-peer-key.txt";

    /// <summary>
    /// Имя файла, который автор ставит, когда он подписан на топик личного диалога:
    /// до этого читателям отправлять конверты рано — сообщение не дойдёт до подписчика.
    /// </summary>
    public const string AuthorReadyFileName = "exchange-author-ready.txt";

    /// <summary>
    /// Имя файла, который читатель ставит, когда новый состав авторов уже применён:
    /// до этого автор не публикует новости, иначе они придут к читателю в старой эпохе
    /// и будут отклонены (AU-04).
    /// </summary>
    public const string ReadyFileName = "exchange-reader-ready.txt";

    /// <summary>Разбор параметров командной строки. Без --exchange приложение запускается как обычно.</summary>
    public static ExchangeOptions? TryParse(string[] args)
    {
        string? role = null;
        string? exchange = null;
        string? report = null;
        var timeout = 120;
        var host = "127.0.0.1";

        foreach (var arg in args)
        {
            if (arg.StartsWith("--exchange=", StringComparison.OrdinalIgnoreCase))
            {
                role = arg["--exchange=".Length..].Trim().ToLowerInvariant();
            }
            else if (arg.StartsWith("--exchange-dir=", StringComparison.OrdinalIgnoreCase))
            {
                exchange = arg["--exchange-dir=".Length..];
            }
            else if (arg.StartsWith("--exchange-report=", StringComparison.OrdinalIgnoreCase))
            {
                report = arg["--exchange-report=".Length..];
            }
            else if (arg.StartsWith("--exchange-timeout=", StringComparison.OrdinalIgnoreCase)
                     && int.TryParse(arg["--exchange-timeout=".Length..], out var seconds))
            {
                timeout = seconds;
            }
            else if (arg.StartsWith("--exchange-host=", StringComparison.OrdinalIgnoreCase))
            {
                host = arg["--exchange-host=".Length..];
            }
        }

        if (role is null)
        {
            return null;
        }

        var parsedRole = role switch
        {
            "author" or "автор" => ExchangeRole.Author,
            "reader" or "читатель" => ExchangeRole.Reader,
            _ => (ExchangeRole?)null,
        };

        if (parsedRole is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(exchange))
        {
            exchange = Path.Combine(Path.GetTempPath(), "roy-exchange");
        }

        return new ExchangeOptions(
            parsedRole.Value,
            exchange,
            report,
            timeout,
            host);
    }
}
