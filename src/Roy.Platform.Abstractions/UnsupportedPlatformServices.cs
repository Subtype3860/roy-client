namespace Roy.Platform.Abstractions;

/// <summary>
/// Значок в трее там, где трея нет (телефон): приложение работает, только пока
/// открыт экран (§4.3, CA-06).
/// </summary>
public sealed class UnsupportedTrayIcon : ITrayIcon
{
    public bool IsSupported => false;

    public bool IsVisible => false;

    public void Show(string tooltip)
    {
        // Трея на этой платформе нет: показывать нечего.
    }

    public void Hide()
    {
    }

    /// <summary>Событие есть в интерфейсе, но на этой платформе не возникает.</summary>
    public event Action? OpenRequested
    {
        add { }
        remove { }
    }

    /// <summary>Событие есть в интерфейсе, но на этой платформе не возникает.</summary>
    public event Action? ExitRequested
    {
        add { }
        remove { }
    }
}

/// <summary>
/// Автозапуск там, где его нет (телефон): после перезагрузки приложение
/// само не запускается (§4.3, Q-09).
/// </summary>
public sealed class UnsupportedAutoStartService : IAutoStartService
{
    public bool IsSupported => false;

    public bool IsEnabled => false;

    public void SetEnabled(bool enabled)
    {
        // Автозапуск на этой платформе не поддерживается.
    }
}
