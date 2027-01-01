using Roy.Platform.Abstractions;

namespace Roy.Platform.Desktop;

/// <summary>
/// Заглушка для платформ без трея: фоновая работа и системные уведомления
/// на них не поддерживаются (§4.3), приложение живёт, только пока открыто окно.
/// </summary>
public sealed class NullTrayService : ITrayIcon, ISystemNotifier
{
    /// <summary>Трей на этой платформе не поддерживается.</summary>
    public bool IsSupported => false;

    /// <summary>Значок не показан.</summary>
    public bool IsVisible => false;

    /// <summary>Пользователь открыл приложение из трея: трея нет, события не бывает.</summary>
    public event Action? OpenRequested
    {
        add { }
        remove { }
    }

    /// <summary>Пользователь попросил завершить приложение: трея нет, события не бывает.</summary>
    public event Action? ExitRequested
    {
        add { }
        remove { }
    }

    /// <summary>Показать значок нечем: трей на платформе не поддерживается.</summary>
    public void Show(string tooltip)
    {
    }

    /// <summary>Убирать нечего: значок не показан.</summary>
    public void Hide()
    {
    }

    /// <summary>Системные уведомления на платформе не поддерживаются.</summary>
    void ISystemNotifier.Show(SystemNotification notification)
    {
    }
}
