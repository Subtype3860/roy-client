using System.Collections.ObjectModel;
using Roy.Application.UseCases;

namespace Roy.Ui.ViewModels;

/// <summary>
/// Сведения о приватности (ST-01, §10.4): чего приложение не делает, что видно сети,
/// какие внешние сервисы задействованы и где лежат локальные данные.
/// </summary>
public sealed class PrivacyViewModel : ViewModelBase
{
    private readonly CallSettingsService? _settings;

    public PrivacyViewModel(string dataRoot, CallSettingsService? settings = null)
    {
        _settings = settings;

        DataRootText = string.IsNullOrWhiteSpace(dataRoot)
            ? "Каталог данных выбирает платформа."
            : dataRoot;
    }

    /// <summary>Каталог локальных данных: там база, ключи и кэш (§5.6).</summary>
    public string DataRootText { get; }

    /// <summary>Внешние сервисы, задействованные по настройкам: адреса STUN/TURN.</summary>
    public ObservableCollection<string> ExternalServices { get; } = [];

    /// <summary>Есть ли внешние сервисы: по умолчанию — нет (§10.4).</summary>
    public bool HasExternalServices => ExternalServices.Count > 0;

    /// <summary>Что приложение не делает: без аккаунта, без облака, без трекинга (§10.4).</summary>
    public string NotDoingText =>
        "Нет аккаунта и входа, нет облачных настроек и синхронизации с сервером, нет рекламы, "
        + "трекинга и аналитики. Телеметрия и автоматическая отправка crash-логов отсутствуют: "
        + "диагностические данные не собираются и никуда не отправляются (ST-04).";

    /// <summary>Что видно сети: состав подписок и служебные метаданные (§10.4).</summary>
    public string NetworkSeesText =>
        "Пиры gossipsub и DHT видят идентификатор канала, ключ автора, время и объём "
        + "передаваемых данных. Служебные метаданные сигналинга звонка (адрес пира и "
        + "идентификатор вызова) тоже видны транспорту. Содержимое каналов в версии 1.0 "
        + "не шифруется — скрыть состав подписок нельзя, это зафиксировано в политике "
        + "приватности и в отчёте об угрозах.";

    /// <summary>Внешние сервисы: по умолчанию клиент не обращается ни к каким (§10.4).</summary>
    public string ExternalServicesText => HasExternalServices
        ? "Адреса ниже заданы вами: клиент обращается к ним только для определения внешнего "
          + "адреса и, если нужно, для ретрансляции медиа через TURN."
        : "Внешних сервисов нет: клиент не обращается к STUN и TURN, пока вы не укажете "
          + "адреса в настройках звонков.";

    /// <summary>Куда уходит полная политика приватности.</summary>
    public string PolicyText =>
        "Полная политика приватности и описание угроз — в файлах docs/PRIVACY.md и "
        + "docs/THREAT_MODEL.md рядом с программой.";

    /// <summary>Обновляет список внешних сервисов из настроек звонков.</summary>
    public void Refresh()
    {
        ExternalServices.Clear();

        if (_settings is not null)
        {
            foreach (var server in _settings.Current.Servers)
            {
                ExternalServices.Add(server);
            }
        }
    }
}
