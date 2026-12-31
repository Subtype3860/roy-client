using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace Roy.Ui.Controls;

/// <summary>
/// QR-код для строки: рисуется по модульной матрице, поэтому не зависит от растровых
/// библиотек и остаётся резким при любом масштабе (§9.3, ID-02, ID-05, AU-03).
/// </summary>
public class QrCodeView : Control
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<QrCodeView, string?>(nameof(Text));

    /// <summary>Содержимое QR-кода.</summary>
    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    /// <summary>Отступ вокруг кода в модулях (типовая «тихая зона» — 4 модуля).</summary>
    public static readonly StyledProperty<int> QuietZoneProperty =
        AvaloniaProperty.Register<QrCodeView, int>(nameof(QuietZone), 2);

    public int QuietZone
    {
        get => GetValue(QuietZoneProperty);
        set => SetValue(QuietZoneProperty, value);
    }

    static QrCodeView()
    {
        AffectsRender<QrCodeView>(TextProperty, QuietZoneProperty);
    }

    public override void Render(DrawingContext context)
    {
        var text = Text;
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        // Содержимое не помещается в QR-код — код не показывается, ссылка остаётся в тексте.
        if (!QrMatrix.TryCreate(text, out var matrix, out _) || matrix is null)
        {
            return;
        }

        var modules = matrix.Size;
        var quiet = Math.Max(0, QuietZone);
        var total = modules + quiet * 2;

        var side = Math.Min(Bounds.Width, Bounds.Height);
        if (side <= 0 || total <= 0)
        {
            return;
        }

        var module = side / total;
        var originX = (Bounds.Width - module * total) / 2;
        var originY = (Bounds.Height - module * total) / 2;

        var background = new ImmutableSolidColorBrush(Color.Parse("#FFFFFF"));
        var foreground = new ImmutableSolidColorBrush(Color.Parse("#101418"));

        context.FillRectangle(background, new Rect(originX, originY, module * total, module * total));

        for (var y = 0; y < modules; y++)
        {
            for (var x = 0; x < modules; x++)
            {
                if (!matrix[x, y])
                {
                    continue;
                }

                context.FillRectangle(
                    foreground,
                    new Rect(
                        originX + (x + quiet) * module,
                        originY + (y + quiet) * module,
                        module,
                        module));
            }
        }
    }
}
