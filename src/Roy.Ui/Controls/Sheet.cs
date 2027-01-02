using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;

namespace Roy.Ui.Controls;

/// <summary>
/// Модальный лист (AC-19): затемняет экран и закрывается по Esc.
/// Команда закрытия задаётся свойством <see cref="CloseCommand"/>.
/// </summary>
public sealed class Sheet : Border
{
    /// <summary>Команда закрытия листа.</summary>
    public static readonly StyledProperty<ICommand?> CloseCommandProperty =
        AvaloniaProperty.Register<Sheet, ICommand?>(nameof(CloseCommand));

    /// <summary>Команда закрытия листа: выполняется по Esc.</summary>
    public ICommand? CloseCommand
    {
        get => GetValue(CloseCommandProperty);
        set => SetValue(CloseCommandProperty, value);
    }
}
