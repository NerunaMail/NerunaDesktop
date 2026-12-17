using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Neruna.Core.Mail;

namespace Neruna.Desktop.Controls;

/// <summary>Selected text over a page: areas as shares of the page, so they fit at every zoom.</summary>
internal sealed class PageSelection : Control
{
    public static readonly StyledProperty<IReadOnlyList<PdfArea>?> AreasProperty = AvaloniaProperty.Register<PageSelection, IReadOnlyList<PdfArea>?>(nameof(Areas));

    public static readonly StyledProperty<string?> ColorProperty = AvaloniaProperty.Register<PageSelection, string?>(nameof(Color));

    static PageSelection() => AffectsRender<PageSelection>(AreasProperty, ColorProperty);

    public IReadOnlyList<PdfArea>? Areas
    {
        get => GetValue(AreasProperty);
        set => SetValue(AreasProperty, value);
    }

    public string? Color
    {
        get => GetValue(ColorProperty);
        set => SetValue(ColorProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (Areas is not { Count: > 0 } areas || !Avalonia.Media.Color.TryParse(Color, out var color))
        {
            return;
        }

        var brush = new SolidColorBrush(color, 0.4);
        foreach (var area in areas)
        {
            context.FillRectangle(brush, new Rect(area.Left * Bounds.Width, area.Top * Bounds.Height, area.Width * Bounds.Width, area.Height * Bounds.Height));
        }
    }
}
