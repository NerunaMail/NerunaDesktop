using Avalonia;
using Avalonia.Controls;

namespace Neruna.Desktop.Controls;

/// <summary>
/// Asks for no more than <see cref="Wanted"/> for a long text (it scrolls in itself), but takes all the height it is
/// given – in a star row it fills what the fields around it leave over. A MaxHeight would limit both.
/// </summary>
internal sealed class HeightToFill : Decorator
{
    public static readonly StyledProperty<double> WantedProperty = AvaloniaProperty.Register<HeightToFill, double>(nameof(Wanted), double.PositiveInfinity);

    static HeightToFill() => AffectsMeasure<HeightToFill>(WantedProperty);

    public double Wanted
    {
        get => GetValue(WantedProperty);
        set => SetValue(WantedProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) =>
        base.MeasureOverride(availableSize.WithHeight(Math.Min(availableSize.Height, Wanted)));
}
