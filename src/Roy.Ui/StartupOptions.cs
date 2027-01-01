namespace Roy.Ui;

/// <summary>
/// Параметры запуска клиента: открыть конкретный экран и задать размер окна.
/// Нужны для демонстрации и приёмочной проверки макетов этапа 1 (AC-24).
/// </summary>
public static class StartupOptions
{
    /// <summary>Имя открываемого экрана: «channels», «team», «identity», «compose», «media».</summary>
    public static string? Screen { get; set; }

    /// <summary>Ширина окна в пикселях; null — размер по умолчанию (§9.6).</summary>
    public static double? WindowWidth { get; set; }

    /// <summary>Высота окна в пикселях; null — размер по умолчанию.</summary>
    public static double? WindowHeight { get; set; }

    /// <summary>Адрес пира для автоматического вызова: демонстрация звонка (§9.2).</summary>
    public static string? PeerAddress { get; set; }

    /// <summary>
    /// Режим демонстрации звонка: «call» — начать вызов указанному пиру,
    /// «accept» — принять входящий вызов с видео.
    /// </summary>
    public static string? AutoCall { get; set; }

    /// <summary>Порт прослушивания узла libp2p; null — порт выбирается системой.</summary>
    public static int? ListenPort { get; set; }

    /// <summary>Адрес, объявляемый в инвайтах; null — адрес определяется автоматически.</summary>
    public static string? AdvertisedHost { get; set; }

    /// <summary>Файл, в который пишется адрес узла: демонстрация звонка.</summary>
    public static string? ExportAddressPath { get; set; }

    /// <summary>Файл следа звонка: состояния и счётчики медиа (§10.7).</summary>
    public static string? CallTracePath { get; set; }

    /// <summary>Файл снимка окна: демонстрация экранов (§9.2).</summary>
    public static string? ScreenshotPath { get; set; }

    /// <summary>Пауза перед снимком окна в секундах.</summary>
    public static int ScreenshotDelaySeconds { get; set; } = 15;

    /// <summary>Примечание платформенной головы о каталоге данных: показывается в строке состояния.</summary>
    public static string? DataRootNotice { get; set; }

    /// <summary>Адреса STUN/TURN для звонка (CA-05): пусто — только прямые соединения.</summary>
    public static string[] IceServers { get; set; } = [];
}
