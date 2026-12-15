using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Neruna.Desktop.Views;

/// <summary>
/// Enter and Esc in a dialog window, wherever the focus is: Enter is the visible button marked IsDefault, Esc the one
/// marked IsCancel. Left alone: an open list, calendar or suggestion (they take the key themselves), a focused button
/// (Enter presses that one) and the new line in a text of several lines – there Ctrl+Enter is the default button.
/// </summary>
internal static class DialogKeys
{
    public static void Attach(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        window.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            // These would swallow Enter (tick the box, open the list) instead of leaving it to the default button.
            if (e.Key == Key.Enter && !IsInPopup(e.Source)
                && (e.KeyModifiers == KeyModifiers.Control || (e.KeyModifiers == KeyModifiers.None && SwallowsEnter(e.Source))))
            {
                e.Handled = PressDefault(window);
            }
        }, RoutingStrategies.Tunnel);
        window.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Handled || e.KeyModifiers != KeyModifiers.None || IsInPopup(e.Source))
            {
                return;
            }

            if (e.Key == Key.Enter)
            {
                e.Handled = PressDefault(window);
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                if (Find(window, b => b.IsCancel) is not { } cancel || !Press(cancel))
                {
                    window.Close();
                }
            }
        }, RoutingStrategies.Bubble);
    }

    private static bool PressDefault(Window window)
    {
        if (Find(window, b => b.IsDefault) is not { } button)
        {
            return false;
        }

        // Leaving the field takes over what was just typed there (a date, a number).
        button.Focus();
        Press(button);
        return true;
    }

    private static bool Press(Button button)
    {
        if (!button.IsEffectivelyEnabled || button.Command is not { } command || !command.CanExecute(button.CommandParameter))
        {
            return false;
        }

        command.Execute(button.CommandParameter);
        return true;
    }

    private static Button? Find(Window window, Func<Button, bool> match) =>
        window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => match(b) && b.IsEffectivelyVisible);

    private static bool SwallowsEnter(object? source) => Ancestors(source).Any(c => c switch
    {
        ToggleButton => true,
        ComboBox combo => !combo.IsDropDownOpen,
        CalendarDatePicker picker => !picker.IsDropDownOpen,
        _ => false,
    });

    // Inside a dropped-down list or flyout, shown in its own window or in a layer of this one.
    private static bool IsInPopup(object? source) => Ancestors(source).Any(c => c is PopupRoot or OverlayPopupHost);

    private static IEnumerable<Avalonia.Visual> Ancestors(object? source) =>
        source is Avalonia.Visual visual ? visual.GetSelfAndVisualAncestors() : [];
}
