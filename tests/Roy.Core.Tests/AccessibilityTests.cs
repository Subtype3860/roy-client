using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;
using Roy.Ui.Views;

namespace Roy.Core.Tests;

/// <summary>
/// Доступность и адаптивность интерфейса (AC-19): у каждого элемента управления есть
/// доступное имя — экранный диктор читает основные элементы, touch-цели не меньше
/// 48 dp, ничего не обрезано на экранах от телефона до широкого окна.
/// </summary>
[Collection("ui")]
public sealed class AccessibilityTests
{
    /// <summary>Минимальный размер touch-цели, dp (AC-19).</summary>
    private const double MinimumTouchTarget = 48;

    /// <summary>Экраны приложения (AC-19).</summary>
    private static readonly (string Name, Type Type)[] ScreenList =
    [
        ("Главный экран", typeof(MainView)),
        ("Лента", typeof(FeedView)),
        ("Каналы", typeof(ChannelsView)),
        ("Канал", typeof(ChannelView)),
        ("Комментарии", typeof(CommentsView)),
        ("Новая новость", typeof(ComposeView)),
        ("Личные сообщения", typeof(ChatView)),
        ("Хранилище", typeof(StorageView)),
        ("Звонок", typeof(CallView)),
        ("Личность", typeof(IdentityView)),
        ("Команда", typeof(TeamView)),
        ("Фон", typeof(BackgroundView)),
        ("Блокировки", typeof(BlockedView)),
        ("Приватность", typeof(PrivacyView)),
        ("Медиаредактор", typeof(MediaEditorPanel)),
        ("Конвейер медиа", typeof(MediaPipelineView)),
        ("Плеер", typeof(WebmPlayerView)),
    ];

    /// <summary>Размеры экрана, на которых проверяется вёрстка (AC-19).</summary>
    private static readonly (string Name, int Width, int Height, double Scaling)[] SizeList =
    [
        ("телефон 360 × 640", 360, 640, 1.0),
        ("телефон 412 × 915", 412, 915, 1.0),
        ("окно 960 × 640", 960, 640, 1.0),
        ("окно 1920 × 1080", 1920, 1080, 1.0),
        ("окно 1280 × 800 при масштабе 150 %", 853, 533, 1.5),
    ];

    public static TheoryData<string, Type> Screens()
    {
        var data = new TheoryData<string, Type>();

        foreach (var screen in ScreenList)
        {
            data.Add(screen.Name, screen.Type);
        }

        return data;
    }

    public static TheoryData<string, Type, string, int, int, double> ЭкраныИРазмеры()
    {
        var data = new TheoryData<string, Type, string, int, int, double>();

        foreach (var screen in ScreenList)
        {
            foreach (var size in SizeList)
            {
                data.Add(screen.Name, screen.Type, size.Name, size.Width, size.Height, size.Scaling);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Screens))]
    public async Task У_элементов_управления_есть_доступное_имя(string screen, Type viewType)
    {
        var nameless = await HeadlessUi.RunAsync(() =>
        {
            var view = (Control)Activator.CreateInstance(viewType)!;
            var window = HeadlessUi.Show(view, 1280, 800);

            try
            {
                var problems = new List<string>();

                foreach (var control in view.GetVisualDescendants().OfType<Control>())
                {
                    if (!IsInteractive(control) || !control.IsVisible || IsTemplatePart(control))
                    {
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(AccessibleName(control)))
                    {
                        problems.Add(Describe(control));
                    }
                }

                return problems;
            }
            finally
            {
                window.Close();
            }
        });

        Assert.True(
            nameless.Count == 0,
            $"Экран «{screen}»: без доступного имени {nameless.Count} — {string.Join(", ", nameless)}.");
    }

    [Theory]
    [MemberData(nameof(ЭкраныИРазмеры))]
    public async Task Touch_цели_не_меньше_48_dp(
        string screen,
        Type viewType,
        string size,
        int width,
        int height,
        double scaling)
    {
        var small = await HeadlessUi.RunAsync(() =>
        {
            var view = (Control)Activator.CreateInstance(viewType)!;
            var window = HeadlessUi.Show(view, width, height, scaling);

            try
            {
                var problems = new List<string>();

                foreach (var control in view.GetVisualDescendants().OfType<Control>())
                {
                    if (!IsInteractive(control) || !control.IsVisible || IsTemplatePart(control))
                    {
                        continue;
                    }

                    // Ползунок тянут за бегунок: его размер не считается touch-целью.
                    if (control is Slider)
                    {
                        continue;
                    }

                    var bounds = control.Bounds;
                    if (bounds.Width <= 0 || bounds.Height <= 0)
                    {
                        continue;
                    }

                    if (bounds.Width < MinimumTouchTarget || bounds.Height < MinimumTouchTarget)
                    {
                        problems.Add($"{Describe(control)} — {bounds.Width:F0}×{bounds.Height:F0}");
                    }
                }

                return problems;
            }
            finally
            {
                window.Close();
            }
        });

        Assert.True(
            small.Count == 0,
            $"Экран «{screen}», {size}: touch-цели меньше {MinimumTouchTarget:F0} dp — {string.Join(", ", small)}.");
    }

    [Theory]
    [MemberData(nameof(ЭкраныИРазмеры))]
    public async Task Ничего_не_обрезано(
        string screen,
        Type viewType,
        string size,
        int width,
        int height,
        double scaling)
    {
        var cut = await HeadlessUi.RunAsync(() =>
        {
            var view = (Control)Activator.CreateInstance(viewType)!;
            var window = HeadlessUi.Show(view, width, height, scaling);

            try
            {
                var problems = new List<string>();

                foreach (var control in view.GetVisualDescendants().OfType<Control>())
                {
                    if (!IsInteractive(control) || !control.IsEffectivelyVisible || IsTemplatePart(control))
                    {
                        continue;
                    }

                    // В прокручиваемой области обрезание — норма: элемент можно довернуть.
                    if (IsInsideScroll(control))
                    {
                        continue;
                    }

                    if (IsCutOff(control, window, out var place))
                    {
                        problems.Add($"{Describe(control)} — {place}");
                    }
                }

                return problems;
            }
            finally
            {
                window.Close();
            }
        });

        Assert.True(
            cut.Count == 0,
            $"Экран «{screen}», {size}: обрезано краем окна {cut.Count} — {string.Join(", ", cut)}.");
    }

    /// <summary>Внутренние части шаблонов (шаги числа, кнопки полосы прокрутки): у них
    /// нет собственного смысла — имя и размер задаёт внешний элемент.</summary>
    private static bool IsTemplatePart(Control control)
    {
        Visual? parent = control.GetVisualParent();

        while (parent is not null)
        {
            if (parent is NumericUpDown || parent is ScrollBar || parent is Track)
            {
                return true;
            }

            parent = parent.GetVisualParent();
        }

        return false;
    }

    /// <summary>Элемент внутри прокручиваемой области: обрезание допустимо.</summary>
    private static bool IsInsideScroll(Control control)
    {
        Visual? parent = control.GetVisualParent();

        while (parent is not null)
        {
            if (parent is ScrollViewer || parent is Popup)
            {
                return true;
            }

            parent = parent.GetVisualParent();
        }

        return false;
    }

    /// <summary>Вылезает ли элемент за края окна.</summary>
    private static bool IsCutOff(Control control, Window window, out string place)
    {
        place = string.Empty;
        var origin = control.TranslatePoint(new Point(0, 0), window);
        if (origin is null)
        {
            return false;
        }

        var client = window.ClientSize;
        var cut = origin.Value.X < -1
            || origin.Value.Y < -1
            || origin.Value.X + control.Bounds.Width > client.Width + 1
            || origin.Value.Y + control.Bounds.Height > client.Height + 1;

        if (cut)
        {
            place = string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                "{0:F0},{1:F0} {2:F0}×{3:F0} при окне {4:F0}×{5:F0}",
                origin.Value.X,
                origin.Value.Y,
                control.Bounds.Width,
                control.Bounds.Height,
                client.Width,
                client.Height);
        }

        return cut;
    }

    /// <summary>Интерактивный элемент: с ним работает пользователь.</summary>
    private static bool IsInteractive(Control control)
        => control is Button
            || control is TextBox
            || control is ComboBox
            || control is Slider
            || control is NumericUpDown;

    /// <summary>Доступное имя элемента: подпись или содержимое.</summary>
    private static string AccessibleName(Control control)
    {
        var name = AutomationProperties.GetName(control);
        if (!string.IsNullOrWhiteSpace(name))
        {
            return name;
        }

        return control switch
        {
            Button button => button.Content as string ?? string.Empty,
            TextBox box => box.PlaceholderText ?? string.Empty,
            _ => string.Empty,
        };
    }

    /// <summary>Краткое описание элемента для сообщения об ошибке.</summary>
    private static string Describe(Control control)
    {
        var name = AutomationProperties.GetName(control);
        if (!string.IsNullOrWhiteSpace(name))
        {
            return name;
        }

        return control switch
        {
            Button button when button.Content is string content => content,
            TextBox box when box.PlaceholderText is string placeholder => placeholder,
            _ => control.GetType().Name,
        };
    }
}
