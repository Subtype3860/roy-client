using System.Text.Json.Nodes;

namespace Roy.Application.Abstractions;

/// <summary>
/// Подпись и проверка сигналов звонка (CA-03): сигнал защищается ключом устройства,
/// а отправитель сверяется с составом известных каналов.
/// </summary>
public interface ICallSignalAuthenticator
{
    /// <summary>Подписывает тело сигнала под ключом устройства.</summary>
    Task<JsonObject> SignAsync(string topic, JsonObject body, CancellationToken cancellationToken = default);

    /// <summary>Проверяет конверт сигнала: подпись, топик и отправитель.</summary>
    Task<CallSignalCheck> VerifyAsync(string topic, JsonObject envelope, CancellationToken cancellationToken = default);
}

/// <summary>Результат проверки сигнала звонка: принят или отклонён с причиной.</summary>
public sealed record CallSignalCheck(bool Accepted, string? Error, string? Signer, JsonObject? Body = null)
{
    public static CallSignalCheck Accept(string signer, JsonObject body) => new(true, null, signer, body);

    public static CallSignalCheck Reject(string error) => new(false, error, null);
}
