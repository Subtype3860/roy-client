using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Roy.Ui.ViewModels;

namespace Roy.Ui;

/// <summary>Сопоставляет модель представления с представлением по соглашению имён.</summary>
public class ViewLocator : IDataTemplate
{
    public Control? Build(object? param)
    {
        if (param is null)
        {
            return null;
        }

        var name = param.GetType().FullName!.Replace("ViewModel", "View", StringComparison.Ordinal);
        var type = Type.GetType(name);
        return type is not null
            ? (Control)Activator.CreateInstance(type)!
            : new TextBlock { Text = "Не найдено: " + name };
    }

    public bool Match(object? data) => data is ViewModelBase;
}