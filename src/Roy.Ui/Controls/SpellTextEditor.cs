using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using Roy.Core.Spelling;

namespace Roy.Ui.Controls;

/// <summary>
/// Поле ввода текста с проверкой орфографии (§6.11, AC-12): опечатки
/// подчёркиваются прямо в тексте, по нажатию на слово вызывается подсказка.
/// Текст не покидает устройство: проверка идёт по локальному словарю.
/// </summary>
public sealed class SpellTextEditor : Control
{
    private static readonly Typeface DefaultTypeface = new(FontFamily.Default);

    private readonly Dictionary<char, double> _charWidths = [];

    private List<LineInfo> _lines = [];
    private double _lineHeight = 21;
    private double _baseline = 16;
    private int _caret;
    private int _anchor;
    private bool _dragging;
    private double _scrollOffset;

    public SpellTextEditor()
    {
        Focusable = true;
        ClipToBounds = true;
    }

    /// <summary>Текст поля.</summary>
    public static readonly StyledProperty<string> TextProperty =
        AvaloniaProperty.Register<SpellTextEditor, string>(nameof(Text), string.Empty, true, BindingMode.TwoWay);

    /// <summary>Подсказка, когда текст пуст.</summary>
    public static readonly StyledProperty<string> PlaceholderProperty =
        AvaloniaProperty.Register<SpellTextEditor, string>(nameof(Placeholder), string.Empty);

    /// <summary>Опечатки, которые подчёркиваются в тексте.</summary>
    public static readonly StyledProperty<IReadOnlyList<SpellIssue>> IssuesProperty =
        AvaloniaProperty.Register<SpellTextEditor, IReadOnlyList<SpellIssue>>(nameof(Issues), []);

    /// <summary>Размер шрифта текста.</summary>
    public static readonly StyledProperty<double> EditorFontSizeProperty =
        AvaloniaProperty.Register<SpellTextEditor, double>(nameof(EditorFontSize), 15);

    /// <summary>Поле только для чтения.</summary>
    public static readonly StyledProperty<bool> IsReadOnlyProperty =
        AvaloniaProperty.Register<SpellTextEditor, bool>(nameof(IsReadOnly));

    /// <summary>Цвет подчёркивания опечатки.</summary>
    public static readonly StyledProperty<IBrush?> ErrorBrushProperty =
        AvaloniaProperty.Register<SpellTextEditor, IBrush?>(nameof(ErrorBrush));

    /// <summary>Выбранное слово с опечаткой: интерфейс показывает подсказки и «Заменить».</summary>
    public static readonly StyledProperty<SpellIssue?> SelectedIssueProperty =
        AvaloniaProperty.Register<SpellTextEditor, SpellIssue?>(nameof(SelectedIssue));

    /// <summary>Нажатие на опечатку: приложение показывает подсказки и кнопку «Заменить».</summary>
    public event EventHandler<SpellIssue>? IssueClicked;

    private System.Collections.Specialized.INotifyCollectionChanged? _observed;

    public string Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public string Placeholder
    {
        get => GetValue(PlaceholderProperty);
        set => SetValue(PlaceholderProperty, value);
    }

    public IReadOnlyList<SpellIssue> Issues
    {
        get => GetValue(IssuesProperty);
        set => SetValue(IssuesProperty, value);
    }

    public double EditorFontSize
    {
        get => GetValue(EditorFontSizeProperty);
        set => SetValue(EditorFontSizeProperty, value);
    }

    public bool IsReadOnly
    {
        get => GetValue(IsReadOnlyProperty);
        set => SetValue(IsReadOnlyProperty, value);
    }

    public IBrush? ErrorBrush
    {
        get => GetValue(ErrorBrushProperty);
        set => SetValue(ErrorBrushProperty, value);
    }

    /// <summary>Слово с опечаткой, выбранное в тексте.</summary>
    public SpellIssue? SelectedIssue
    {
        get => GetValue(SelectedIssueProperty);
        set => SetValue(SelectedIssueProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == TextProperty)
        {
            var value = change.GetNewValue<string>() ?? string.Empty;
            if (value != _text)
            {
                _text = value;
                _caret = Math.Clamp(_caret, 0, _text.Length);
                _anchor = Math.Clamp(_anchor, 0, _text.Length);
            }

            InvalidateVisual();
        }
        else if (change.Property == IssuesProperty)
        {
            // Список опечаток пополняется на месте: следим за изменениями коллекции.
            if (_observed is not null)
            {
                _observed.CollectionChanged -= OnIssuesChanged;
                _observed = null;
            }

            if (change.GetNewValue<IReadOnlyList<SpellIssue>>() is System.Collections.Specialized.INotifyCollectionChanged observed)
            {
                _observed = observed;
                _observed.CollectionChanged += OnIssuesChanged;
            }

            InvalidateVisual();
        }
        else if (change.Property == EditorFontSizeProperty)
        {
            InvalidateVisual();
        }
    }

    private void OnIssuesChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        => InvalidateVisual();

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var text = _text;
        Layout();

        var ink = new SolidColorBrush(Color.Parse("#16201A"));
        var muted = new SolidColorBrush(Color.Parse("#687168"));
        var danger = ErrorBrush ?? new SolidColorBrush(Color.Parse("#B3261E"));

        if (text.Length == 0 && !string.IsNullOrEmpty(Placeholder))
        {
            using (context.PushTransform(Matrix.CreateTranslation(0, -_scrollOffset)))
            {
                var hint = CreateFormatted(Placeholder, muted);
                context.DrawText(hint, new Point(0, 0));
            }

            return;
        }

        var selection = new SolidColorBrush(Color.Parse("#4064B5F6"));

        using (context.PushTransform(Matrix.CreateTranslation(0, -_scrollOffset)))
        {
            DrawSelection(context, selection);
            DrawText(context, ink);
            DrawCaret(context);
            DrawIssueMarks(context, danger);
        }
    }

    private string _text = string.Empty;

    private void DrawText(DrawingContext context, IBrush ink)
    {
        for (var i = 0; i < _lines.Count; i++)
        {
            var line = _lines[i];
            if (line.Length == 0)
            {
                continue;
            }

            var formatted = CreateFormatted(_text[line.Start..(line.Start + line.Length)], ink);
            context.DrawText(formatted, new Point(0, i * _lineHeight));
        }
    }

    private void DrawSelection(DrawingContext context, IBrush brush)
    {
        var (from, to) = SelectionRange();
        if (from == to)
        {
            return;
        }

        for (var i = 0; i < _lines.Count; i++)
        {
            var line = _lines[i];
            var lineEnd = line.Start + line.Length;

            var start = Math.Max(from, line.Start);
            var end = Math.Min(to, lineEnd);
            if (end <= start && !(from <= line.Start && to > lineEnd))
            {
                continue;
            }

            if (end < start)
            {
                start = end;
            }

            var x0 = MeasureRange(line.Start, start);
            var x1 = MeasureRange(line.Start, Math.Max(start, end));
            var rect = new Rect(x0, i * _lineHeight, Math.Max(1, x1 - x0), _lineHeight);
            context.FillRectangle(brush, rect);
        }
    }

    private void DrawCaret(DrawingContext context)
    {
        if (!IsFocused)
        {
            return;
        }

        var (position, _) = CaretPosition();
        context.FillRectangle(
            new SolidColorBrush(Color.Parse("#16201A")),
            new Rect(position.X, position.Y, 1.5, _baseline));
    }

    private void DrawIssueMarks(DrawingContext context, IBrush brush)
    {
        var issues = Issues;
        if (issues.Count == 0)
        {
            return;
        }

        var pen = new Pen(brush, 1.4);

        foreach (var issue in issues)
        {
            var lineIndex = FindLine(issue.Start);
            if (lineIndex < 0)
            {
                continue;
            }

            var line = _lines[lineIndex];
            var x0 = MeasureRange(line.Start, issue.Start);
            var x1 = MeasureRange(line.Start, Math.Min(issue.End, line.Start + line.Length));
            if (x1 <= x0)
            {
                continue;
            }

            var y = (lineIndex * _lineHeight) + _baseline + 2.5;
            context.DrawLine(pen, new Point(x0, y), new Point(x1, y));
        }
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);

        if (IsReadOnly || string.IsNullOrEmpty(e.Text))
        {
            return;
        }

        Insert(e.Text);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        if (IsReadOnly)
        {
            return;
        }

        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);

        switch (e.Key)
        {
            case Key.Back:
                DeleteBackward();
                e.Handled = true;
                break;
            case Key.Delete:
                DeleteForward();
                e.Handled = true;
                break;
            case Key.Enter:
                Insert("\n");
                e.Handled = true;
                break;
            case Key.Tab:
                Insert("\t");
                e.Handled = true;
                break;
            case Key.Left:
                MoveCaret(-1, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
                e.Handled = true;
                break;
            case Key.Right:
                MoveCaret(1, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
                e.Handled = true;
                break;
            case Key.Up:
                MoveCaretLine(-1, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
                e.Handled = true;
                break;
            case Key.Down:
                MoveCaretLine(1, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
                e.Handled = true;
                break;
            case Key.Home:
                MoveToLineStart(e.KeyModifiers.HasFlag(KeyModifiers.Shift));
                e.Handled = true;
                break;
            case Key.End:
                MoveToLineEnd(e.KeyModifiers.HasFlag(KeyModifiers.Shift));
                e.Handled = true;
                break;
            case Key.A when ctrl:
                SelectAll();
                e.Handled = true;
                break;
            case Key.C when ctrl:
                CopySelection();
                e.Handled = true;
                break;
            case Key.X when ctrl:
                CopySelection();
                DeleteSelection();
                e.Handled = true;
                break;
            case Key.V when ctrl:
                PasteFromClipboard();
                e.Handled = true;
                break;
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);

        Focus();

        var position = e.GetPosition(this);
        var index = HitTest(position);

        if (e.ClickCount == 2)
        {
            SelectWordAt(index);
        }
        else
        {
            _caret = index;
            _anchor = index;
            _dragging = true;
            e.Pointer.Capture(this);
        }

        var issue = FindIssueAt(index);
        if (issue is not null)
        {
            SetCurrentValue(SelectedIssueProperty, issue);
            IssueClicked?.Invoke(this, issue);
        }

        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);

        if (!_dragging)
        {
            return;
        }

        var position = e.GetPosition(this);
        _caret = HitTest(position);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);

        _dragging = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);

        var delta = e.Delta.Y * 18;
        var content = _lines.Count * _lineHeight;
        var max = Math.Max(0, content - Bounds.Height);

        _scrollOffset = Math.Clamp(_scrollOffset - delta, 0, max);
        InvalidateVisual();
        e.Handled = true;
    }

    /// <summary>Заменяет слово на вариант из подсказки (AC-12: «Заменить»).</summary>
    public void Replace(SpellIssue issue, string replacement)
    {
        if (string.IsNullOrEmpty(replacement))
        {
            return;
        }

        var (from, to) = SelectionRange();
        var start = Math.Min(issue.Start, from);
        var end = Math.Max(issue.End, to);

        var updated = _text[..start] + replacement + _text[end..];
        _caret = start + replacement.Length;
        _anchor = _caret;
        SetCurrentValue(TextProperty, updated);
        InvalidateVisual();
    }

    private void Insert(string value)
    {
        var (from, to) = SelectionRange();
        var updated = _text[..from] + value + _text[to..];
        _caret = from + value.Length;
        _anchor = _caret;
        SetCurrentValue(TextProperty, updated);
        InvalidateVisual();
    }

    private void DeleteBackward()
    {
        var (from, to) = SelectionRange();
        if (from != to)
        {
            DeleteSelection();
            return;
        }

        if (from == 0)
        {
            return;
        }

        var updated = _text[..(from - 1)] + _text[from..];
        _caret = from - 1;
        _anchor = _caret;
        SetCurrentValue(TextProperty, updated);
        InvalidateVisual();
    }

    private void DeleteForward()
    {
        var (from, to) = SelectionRange();
        if (from != to)
        {
            DeleteSelection();
            return;
        }

        if (from >= _text.Length)
        {
            return;
        }

        var updated = _text[..from] + _text[(from + 1)..];
        _caret = from;
        _anchor = _caret;
        SetCurrentValue(TextProperty, updated);
        InvalidateVisual();
    }

    private void DeleteSelection()
    {
        var (from, to) = SelectionRange();
        if (from == to)
        {
            return;
        }

        var updated = _text[..from] + _text[to..];
        _caret = from;
        _anchor = from;
        SetCurrentValue(TextProperty, updated);
        InvalidateVisual();
    }

    private void MoveCaret(int delta, bool extend)
    {
        _caret = Math.Clamp(_caret + delta, 0, _text.Length);
        if (!extend)
        {
            _anchor = _caret;
        }

        EnsureCaretVisible();
        InvalidateVisual();
    }

    private void MoveCaretLine(int delta, bool extend)
    {
        var (position, lineIndex) = CaretPosition();
        var target = Math.Clamp(lineIndex + delta, 0, _lines.Count - 1);
        if (target == lineIndex)
        {
            return;
        }

        var line = _lines[target];
        var offset = position.X;
        var index = FindIndexByOffset(target, offset);
        _caret = index;
        if (!extend)
        {
            _anchor = _caret;
        }

        EnsureCaretVisible();
        InvalidateVisual();
    }

    private void MoveToLineStart(bool extend)
    {
        var (_, lineIndex) = CaretPosition();
        _caret = _lines[lineIndex].Start;
        if (!extend)
        {
            _anchor = _caret;
        }

        InvalidateVisual();
    }

    private void MoveToLineEnd(bool extend)
    {
        var (_, lineIndex) = CaretPosition();
        var line = _lines[lineIndex];
        _caret = line.Start + line.Length;
        if (!extend)
        {
            _anchor = _caret;
        }

        InvalidateVisual();
    }

    private void SelectAll()
    {
        _anchor = 0;
        _caret = _text.Length;
        InvalidateVisual();
    }

    private async void CopySelection()
    {
        var (from, to) = SelectionRange();
        if (from == to)
        {
            return;
        }

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
        {
            return;
        }

        var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.CreateText(_text[from..to]));
        await clipboard.SetDataAsync(transfer).ConfigureAwait(true);
    }

    private async void PasteFromClipboard()
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
        {
            return;
        }

        var data = await clipboard.TryGetDataAsync().ConfigureAwait(true);
        if (data is null)
        {
            return;
        }

        var value = await data.TryGetTextAsync().ConfigureAwait(true);
        if (!string.IsNullOrEmpty(value))
        {
            Insert(value.Replace("\r\n", "\n"));
        }
    }

    private void SelectWordAt(int index)
    {
        if (index < 0 || index >= _text.Length)
        {
            return;
        }

        var start = index;
        while (start > 0 && char.IsLetter(_text[start - 1]))
        {
            start--;
        }

        var end = index;
        while (end < _text.Length && char.IsLetter(_text[end]))
        {
            end++;
        }

        _anchor = start;
        _caret = end;
        InvalidateVisual();
    }

    private SpellIssue? FindIssueAt(int index)
    {
        foreach (var issue in Issues)
        {
            if (index >= issue.Start && index <= issue.End)
            {
                return issue;
            }
        }

        return null;
    }

    private void EnsureCaretVisible()
    {
        var (_, lineIndex) = CaretPosition();
        var top = lineIndex * _lineHeight;
        var bottom = top + _lineHeight;

        if (top < _scrollOffset)
        {
            _scrollOffset = top;
        }
        else if (bottom > _scrollOffset + Bounds.Height)
        {
            _scrollOffset = bottom - Bounds.Height;
        }

        _scrollOffset = Math.Max(0, _scrollOffset);
    }

    private (Point Position, int LineIndex) CaretPosition()
    {
        Layout();

        var lineIndex = FindLine(_caret);
        if (lineIndex < 0)
        {
            lineIndex = 0;
        }

        var line = _lines[lineIndex];
        var x = MeasureRange(line.Start, Math.Clamp(_caret, line.Start, line.Start + line.Length));
        return (new Point(x, lineIndex * _lineHeight), lineIndex);
    }

    private int HitTest(Point position)
    {
        Layout();

        var y = position.Y + _scrollOffset;
        var lineIndex = Math.Clamp((int)Math.Floor(y / _lineHeight), 0, _lines.Count - 1);
        return FindIndexByOffset(lineIndex, position.X);
    }

    private int FindIndexByOffset(int lineIndex, double x)
    {
        if (_lines.Count == 0)
        {
            return 0;
        }

        var line = _lines[Math.Clamp(lineIndex, 0, _lines.Count - 1)];
        var offset = Math.Clamp(x, 0, line.Width);

        var width = 0d;
        for (var i = 0; i < line.Length; i++)
        {
            var next = width + CharWidth(_text[line.Start + i]);
            if (next > offset)
            {
                return line.Start + i;
            }

            width = next;
        }

        return line.Start + line.Length;
    }

    private int FindLine(int position)
    {
        for (var i = 0; i < _lines.Count; i++)
        {
            var line = _lines[i];
            if (position <= line.Start + line.Length)
            {
                return i;
            }
        }

        return _lines.Count - 1;
    }

    private (int From, int To) SelectionRange()
        => _anchor <= _caret ? (_anchor, _caret) : (_caret, _anchor);

    /// <summary>Разбивает текст на строки по ширине поля и считает ширины символов.</summary>
    private void Layout()
    {
        var size = EditorFontSize <= 0 ? 15 : EditorFontSize;
        _lineHeight = Math.Round(size * 1.45);
        _baseline = Math.Round(size * 1.05);

        var maxWidth = Math.Max(40, Bounds.Width);
        var lines = new List<LineInfo>();

        var paragraphStart = 0;
        var index = 0;
        while (index <= _text.Length)
        {
            if (index == _text.Length || _text[index] == '\n')
            {
                var paragraphEnd = index;
                AddWrappedLines(lines, paragraphStart, paragraphEnd, maxWidth);
                paragraphStart = index + 1;
            }

            index++;
        }

        if (lines.Count == 0)
        {
            lines.Add(new LineInfo(0, 0, 0));
        }

        _lines = lines;
    }

    private void AddWrappedLines(List<LineInfo> lines, int start, int end, double maxWidth)
    {
        if (start >= end)
        {
            lines.Add(new LineInfo(start, 0, 0));
            return;
        }

        var lineStart = start;
        var wordStart = start;
        var width = 0d;

        var i = start;
        while (i <= end)
        {
            if (i == end || _text[i] == ' ')
            {
                var wordWidth = MeasureRange(wordStart, i);
                var withSpace = width + (i > lineStart ? CharWidth(' ') : 0) + wordWidth;

                if (withSpace > maxWidth && i > lineStart)
                {
                    lines.Add(new LineInfo(lineStart, wordStart - lineStart, MeasureRange(lineStart, wordStart)));
                    lineStart = wordStart;
                    width = wordWidth;
                }
                else
                {
                    width = withSpace;
                }

                wordStart = i + 1;
            }

            i++;
        }

        lines.Add(new LineInfo(lineStart, end - lineStart, MeasureRange(lineStart, end)));
    }

    private double MeasureRange(int start, int end)
    {
        var width = 0d;
        for (var i = start; i < end && i < _text.Length; i++)
        {
            width += CharWidth(_text[i]);
        }

        return width;
    }

    private double CharWidth(char ch)
    {
        if (_charWidths.TryGetValue(ch, out var cached))
        {
            return cached;
        }

        var formatted = new FormattedText(
            ch.ToString(),
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            DefaultTypeface,
            EditorFontSize <= 0 ? 15 : EditorFontSize,
            Brushes.Black);

        var width = formatted.WidthIncludingTrailingWhitespace;
        _charWidths[ch] = width;
        return width;
    }

    private FormattedText CreateFormatted(string value, IBrush brush)
        => new(
            value,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            DefaultTypeface,
            EditorFontSize <= 0 ? 15 : EditorFontSize,
            brush);

    private readonly record struct LineInfo(int Start, int Length, double Width);
}
