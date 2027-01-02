using Roy.Core.Calls;
using SIPSorcery.Net;

namespace Roy.Infrastructure.Calls;

/// <summary>
/// Сборка конфигурации ICE из настроек звонка (CA-05): адреса STUN/TURN.
/// </summary>
public static class CallIceConfiguration
{
    /// <summary>Конфигурация ICE для соединения: пустая, если серверы не заданы.</summary>
    public static RTCConfiguration Build(CallIceSettings settings)
    {
        var configuration = new RTCConfiguration();

        // Список серверов в конфигурации по умолчанию не создан: создаём его сами.
        configuration.iceServers ??= new List<RTCIceServer>();

        foreach (var server in settings.Servers)
        {
            try
            {
                var parsed = RTCIceServer.Parse(server);
                if (parsed is not null)
                {
                    configuration.iceServers.Add(parsed);
                }
            }
            catch (Exception)
            {
                // Некорректный адрес не должен ронять звонок: сервер просто не используется.
            }
        }

        // «Всегда через TURN»: кандидаты собираются только релейные, прямой IP скрыт (CA-10).
        configuration.iceTransportPolicy = settings.RelayOnly
            ? RTCIceTransportPolicy.relay
            : RTCIceTransportPolicy.all;

        return configuration;
    }
}
