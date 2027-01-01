using Roy.Application.Abstractions;
using Roy.Core.Calls;

namespace Roy.Desktop;

/// <summary>
/// Параметры headless-прогона звонка между двумя экземплярами приложения (PoC этапа 0, §5.10).
/// </summary>
internal sealed record CallOptions(
    CallScenarioRole Role,
    CallResponseMode ResponseMode,
    string ExchangeDirectory,
    string? WebmPath,
    string? ReportPath,
    int Width,
    int Height,
    int FrameRate,
    int DurationSeconds,
    int TimeoutSeconds,
    string AdvertisedHost)
{
    /// <summary>Адреса STUN/TURN для прогона (CA-05).</summary>
    public CallIceSettings Ice { get; init; } = CallIceSettings.Empty;

    /// <summary>Имя файла с приглашением в канал: его пишет вызывающий.</summary>
    public const string InviteFileName = "invite.txt";

    /// <summary>Имя файла с адресом вызываемого: его пишет вызываемый.</summary>
    public const string PeerFileName = "peer.txt";

    /// <summary>
    /// Имя файла с ключом устройства вызываемого: его пишет вызываемый.
    /// Ключ нужен владельцу канала, чтобы включить вызываемого в состав авторов:
    /// сигналы звонка от постороннего отбрасываются (CA-03).
    /// </summary>
    public const string PeerKeyFileName = "peer-key.txt";

    /// <summary>
    /// Разбор параметров командной строки. Без --call приложение запускается как обычно.
    /// </summary>
    public static CallOptions? TryParse(string[] args)
    {
        string? role = null;
        string? exchange = null;
        string? webm = null;
        string? report = null;
        var width = CallCodecPolicy.StartWidth;
        var height = CallCodecPolicy.StartHeight;
        var frameRate = 30;
        var duration = 10;
        var timeout = 90;
        var host = "127.0.0.1";
        var response = CallResponseMode.Answer;

        foreach (var arg in args)
        {
            if (arg.StartsWith("--call=", StringComparison.OrdinalIgnoreCase))
            {
                role = arg["--call=".Length..].Trim().ToLowerInvariant();
            }
            else if (arg.StartsWith("--call-dir=", StringComparison.OrdinalIgnoreCase))
            {
                exchange = arg["--call-dir=".Length..];
            }
            else if (arg.StartsWith("--call-webm=", StringComparison.OrdinalIgnoreCase))
            {
                webm = arg["--call-webm=".Length..];
            }
            else if (arg.StartsWith("--call-report=", StringComparison.OrdinalIgnoreCase))
            {
                report = arg["--call-report=".Length..];
            }
            else if (arg.StartsWith("--call-profile=", StringComparison.OrdinalIgnoreCase))
            {
                var value = arg["--call-profile=".Length..];
                var at = value.IndexOf('@');
                var size = at > 0 ? value[..at] : value;
                var rate = at > 0 ? value[(at + 1)..] : "30";
                var parts = size.Split('x', 'X');
                if (parts.Length == 2
                    && int.TryParse(parts[0], out var w)
                    && int.TryParse(parts[1], out var h)
                    && int.TryParse(rate, out var fps))
                {
                    width = w;
                    height = h;
                    frameRate = fps;
                }
            }
            else if (arg.StartsWith("--call-seconds=", StringComparison.OrdinalIgnoreCase)
                     && int.TryParse(arg["--call-seconds=".Length..], out var seconds))
            {
                duration = seconds;
            }
            else if (arg.StartsWith("--call-timeout=", StringComparison.OrdinalIgnoreCase)
                     && int.TryParse(arg["--call-timeout=".Length..], out var limit))
            {
                timeout = limit;
            }
            else if (arg.StartsWith("--call-host=", StringComparison.OrdinalIgnoreCase))
            {
                host = arg["--call-host=".Length..];
            }
            else if (arg.StartsWith("--call-response=", StringComparison.OrdinalIgnoreCase))
            {
                // Ответ вызываемого: принять, отклонить или сообщить о занятости (§5.10).
                response = arg["--call-response=".Length..].Trim().ToLowerInvariant() switch
                {
                    "reject" or "отклонить" => CallResponseMode.Reject,
                    "busy" or "занят" => CallResponseMode.Busy,
                    _ => CallResponseMode.Answer,
                };
            }
        }

        if (role is null)
        {
            return null;
        }

        var parsedRole = role switch
        {
            "caller" or "вызывающий" => CallScenarioRole.Caller,
            "callee" or "вызываемый" => CallScenarioRole.Callee,
            _ => (CallScenarioRole?)null,
        };

        if (parsedRole is null)
        {
            return null;
        }

        return new CallOptions(
            parsedRole.Value,
            response,
            exchange ?? Path.Combine(Path.GetTempPath(), "roy-call-" + parsedRole.Value.ToString().ToLowerInvariant()),
            webm,
            report,
            width,
            height,
            frameRate,
            duration,
            timeout,
            host)
        {
            Ice = IceOptions.Parse(args, out _),
        };
    }
}
