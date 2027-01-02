using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace Roy.Ui.Controls;

/// <summary>
/// Закрытие листа по Esc (AC-19): клавиатура работает так же, как мышь.
/// Листом считается элемент <see cref="Sheet"/> с командой закрытия.
/// </summary>
public static class SheetEscape
{
    /// <summary>
    /// Обрабатывает Esc на корне экрана: закрывает верхний открытый лист.
    /// </summary>
    /// <returns>true — лист закрыт.</returns>
    public static bool HandleEscape(Control root, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || e.Handled)
        {
            return false;
        }

        if (!Close(root))
        {
            return false;
        }

        e.Handled = true;
        return true;
    }

    /// <summary>
    /// Закрывает верхний открытый лист внутри корня: листы перечислены снизу вверх,
    /// поэтому сначала закрывается тот, что лежит поверх остальных.
    /// </summary>
    public static bool Close(Visual root)
    {
        var sheets = root.GetVisualDescendants()
            .OfType<Sheet>()
            .Where(sheet => sheet.IsEffectivelyVisible)
            .Reverse();

        foreach (var sheet in sheets)
        {
            var command = sheet.CloseCommand;
            if (command is null || !command.CanExecute(null))
            {
                continue;
            }

            command.Execute(null);
            return true;
        }

        return false;
    }
}
