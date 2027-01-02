using System.ComponentModel;
using System.Windows.Input;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Roy.Ui.Controls;
using Roy.Ui.ViewModels;
using Roy.Ui.Views;

namespace Roy.Core.Tests;

/// <summary>
/// Работа с клавиатуры (AC-19): лист закрывается по Esc, кнопка нажимается по Enter,
/// всё то же самое, что и мышью.
/// </summary>
[Collection("ui")]
public sealed class KeyboardTests
{
    [Fact]
    public async Task Esc_на_экране_канала_закрывает_лист_блокировки()
    {
        var problem = await HeadlessUi.RunAsync(() =>
        {
            var stub = new BlockSheetStub { IsBlockSheetOpen = true };
            var view = new ChannelView { DataContext = stub };
            var window = HeadlessUi.Show(view, 1280, 800);

            try
            {
                var sheet = FindSheet(view, "Заблокировать канал?");
                if (sheet is null)
                {
                    return "Лист блокировки не найден на экране канала.";
                }

                // Фокус внутри экрана: Esc должен дойти до корня экрана.
                if (!FocusFirst(view))
                {
                    return "Ни один элемент экрана не взял фокус.";
                }

                Dispatcher.UIThread.RunJobs();

                window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
                Dispatcher.UIThread.RunJobs();

                if (stub.CloseBlockSheetCommand.Executions != 1)
                {
                    return $"Команда закрытия выполнена {stub.CloseBlockSheetCommand.Executions} раз, ожидался один.";
                }

                if (stub.IsBlockSheetOpen)
                {
                    return "Лист блокировки остался открытым.";
                }

                if (sheet.IsVisible)
                {
                    return "Лист блокировки остался на экране.";
                }

                return string.Empty;
            }
            finally
            {
                window.Close();
            }
        });

        Assert.True(string.IsNullOrEmpty(problem), problem);
    }

    [Fact]
    public async Task Enter_нажимает_кнопку_листа()
    {
        var problem = await HeadlessUi.RunAsync(() =>
        {
            var stub = new BlockSheetStub { IsBlockSheetOpen = true };
            var view = new ChannelView { DataContext = stub };
            var window = HeadlessUi.Show(view, 1280, 800);

            try
            {
                var sheet = FindSheet(view, "Заблокировать канал?");
                var cancel = sheet?.GetVisualDescendants()
                    .OfType<Button>()
                    .FirstOrDefault(b => b.Content is string text && text == "Отмена");

                if (cancel is null)
                {
                    return "Кнопка «Отмена» листа блокировки не найдена.";
                }

                if (!cancel.Focus())
                {
                    return "Кнопка «Отмена» не взяла фокус.";
                }

                Dispatcher.UIThread.RunJobs();

                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.None, null);
                Dispatcher.UIThread.RunJobs();

                return stub.CloseBlockSheetCommand.Executions == 1
                    ? string.Empty
                    : $"Кнопка нажата {stub.CloseBlockSheetCommand.Executions} раз, ожидался один.";
            }
            finally
            {
                window.Close();
            }
        });

        Assert.True(string.IsNullOrEmpty(problem), problem);
    }

    [Fact]
    public async Task Esc_в_медиаредакторе_убирает_подтверждение_отмены()
    {
        var problem = await HeadlessUi.RunAsync(() =>
        {
            var vm = new MediaEditorViewModel { ShowCancelConfirm = true };
            var view = new MediaEditorPanel { DataContext = vm };
            var window = HeadlessUi.Show(view, 900, 700);

            try
            {
                if (!FocusFirst(view))
                {
                    return "Ни один элемент редактора не взял фокус.";
                }

                Dispatcher.UIThread.RunJobs();

                window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
                Dispatcher.UIThread.RunJobs();

                return vm.ShowCancelConfirm
                    ? "Подтверждение отмены осталось на экране."
                    : string.Empty;
            }
            finally
            {
                window.Close();
            }
        });

        Assert.True(string.IsNullOrEmpty(problem), problem);
    }

    [Fact]
    public async Task Esc_в_медиаредакторе_выходит_из_редактора()
    {
        var problem = await HeadlessUi.RunAsync(() =>
        {
            var vm = new MediaEditorViewModel();
            var closed = false;
            vm.OnCancel = () => closed = true;

            var view = new MediaEditorPanel { DataContext = vm };
            var window = HeadlessUi.Show(view, 900, 700);

            try
            {
                if (!FocusFirst(view))
                {
                    return "Ни один элемент редактора не взял фокус.";
                }

                Dispatcher.UIThread.RunJobs();

                window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
                Dispatcher.UIThread.RunJobs();

                return closed
                    ? string.Empty
                    : "Редактор не закрылся по Esc.";
            }
            finally
            {
                window.Close();
            }
        });

        Assert.True(string.IsNullOrEmpty(problem), problem);
    }

    [Fact]
    public async Task Tab_переводит_фокус_на_следующий_элемент()
    {
        var problem = await HeadlessUi.RunAsync(() =>
        {
            var stub = new BlockSheetStub { IsBlockSheetOpen = true };
            var view = new ChannelView { DataContext = stub };
            var window = HeadlessUi.Show(view, 1280, 800);

            try
            {
                if (!FocusFirst(view))
                {
                    return "Ни один элемент экрана не взял фокус.";
                }

                var manager = TopLevel.GetTopLevel(view)?.FocusManager;
                var before = manager?.GetFocusedElement();

                window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.None, null);
                Dispatcher.UIThread.RunJobs();

                var after = manager?.GetFocusedElement();
                if (after is null)
                {
                    return "После Tab фокус пропал.";
                }

                return after == before
                    ? "Tab не перевёл фокус на следующий элемент."
                    : string.Empty;
            }
            finally
            {
                window.Close();
            }
        });

        Assert.True(string.IsNullOrEmpty(problem), problem);
    }

    [Fact]
    public async Task Esc_не_закрывает_лист_с_недоступной_командой()
    {
        var problem = await HeadlessUi.RunAsync(() =>
        {
            var command = new TestCommand { CanExecuteResult = false };
            var sheet = new Sheet { CloseCommand = command };
            var root = new StackPanel { Children = { sheet } };
            var window = HeadlessUi.Show(root, 400, 300);

            try
            {
                return SheetEscape.Close(root)
                    ? "Лист закрылся, хотя команда была недоступна."
                    : string.Empty;
            }
            finally
            {
                window.Close();
            }
        });

        Assert.True(string.IsNullOrEmpty(problem), problem);
    }

    /// <summary>Лист с заголовком: оверлей, в котором лежит этот заголовок.</summary>
    private static Sheet? FindSheet(Control view, string title)
        => view.GetVisualDescendants()
            .OfType<Sheet>()
            .FirstOrDefault(s => s.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == title));

    /// <summary>
    /// Фокус на первом доступном элементе экрана — как если бы пользователь нажал Tab.
    /// Не каждый элемент берёт фокус, поэтому перебираем их по очереди.
    /// </summary>
    private static bool FocusFirst(Control view)
    {
        foreach (var candidate in view.GetVisualDescendants()
            .OfType<Control>()
            .Where(c => c.Focusable && c.IsEffectivelyVisible && c.IsEnabled))
        {
            if (candidate.Focus())
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Заглушка модели экрана канала: только то, что нужно листу блокировки.</summary>
    private sealed class BlockSheetStub : INotifyPropertyChanged
    {
        private bool _isBlockSheetOpen;

        public BlockSheetStub()
        {
            CloseBlockSheetCommand = new TestCommand(() => IsBlockSheetOpen = false);
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public bool IsBlockSheetOpen
        {
            get => _isBlockSheetOpen;
            set
            {
                if (_isBlockSheetOpen == value)
                {
                    return;
                }

                _isBlockSheetOpen = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsBlockSheetOpen)));
            }
        }

        public TestCommand CloseBlockSheetCommand { get; }
    }

    /// <summary>Команда для проверок: считает выполнения и выполняет действие.</summary>
    private sealed class TestCommand : ICommand
    {
        private readonly Action? _action;

        public TestCommand(Action? action = null) => _action = action;

        public event EventHandler? CanExecuteChanged
        {
            add { }
            remove { }
        }

        public int Executions { get; private set; }

        public bool CanExecuteResult { get; init; } = true;

        public bool CanExecute(object? parameter) => CanExecuteResult;

        public void Execute(object? parameter)
        {
            Executions++;
            _action?.Invoke();
        }
    }
}
