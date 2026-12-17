using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Neruna.Desktop.Infrastructure;
using Neruna.Desktop.ViewModels;

namespace Neruna.Desktop.Views;

/// <summary>
/// One of the calendar's dialogs in a window of its own (see <see cref="MainWindowViewModel.OpenDialog"/>): not modal and
/// not owned, so the main window stays usable and can come in front of it.
/// </summary>
internal sealed class DialogWindow : Window
{
    private const double TitleBar = 40;

    /// <summary>The event's size is remembered, wherever it is opened from.</summary>
    internal const string EventWindow = "window.dialog.event";

    private static readonly Dictionary<ViewModelBase, DialogWindow> Open = [];

    private DialogWindow(ViewModelBase dialog)
    {
        DataContext = dialog;
        Title = (dialog as IWindowDialog)?.WindowTitle;
        // The event scrolls itself, with its buttons always in sight.
        Content = dialog is EventEditorViewModel
            ? new ContentControl { Content = dialog }
            : new ScrollViewer
            {
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                Content = new ContentControl { Content = dialog, Margin = new Thickness(24, 18) },
            };
        this.Bind(BackgroundProperty, this.GetResourceObservable("PaneBackgroundBrush"));
        DialogKeys.Attach(this);
    }

    protected override Type StyleKeyOverride => typeof(Window);

    /// <summary>The window of this dialog while it is open.</summary>
    internal static DialogWindow? Of(ViewModelBase dialog) => Open.GetValueOrDefault(dialog);

    /// <summary>Opens, brings forward and closes the dialog windows as the main window asks.</summary>
    public static void Attach(MainWindowViewModel main, UiLayout layout, Window mainWindow)
    {
        ArgumentNullException.ThrowIfNull(main);
        main.DialogOpened += (_, dialog) => Show(main, layout, mainWindow, dialog);
        main.DialogActivated += (_, dialog) => Of(dialog)?.BringForward();
        main.DialogClosed += (_, dialog) => Of(dialog)?.Close();
    }

    private static void Show(MainWindowViewModel main, UiLayout layout, Window mainWindow, ViewModelBase dialog)
    {
        // Over the window it was opened from (the calendar's own one, the main window, the event's details).
        var lifetime = Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
        var from = lifetime?.Windows.FirstOrDefault(w => w.IsActive) ?? mainWindow;
        var window = new DialogWindow(dialog) { Icon = mainWindow.Icon };
        var (name, width, height) = LayoutOf(dialog);
        (window.Width, window.Height, window.MinWidth, window.MinHeight) = (width, height, 480, 240);
        if (name is null)
        {
            // Short ones are as high as their content.
            FitHeight(window);
            if (dialog is EventEditorViewModel)
            {
                layout.TrackFittedWindow(window, EventWindow);
            }
        }
        else
        {
            layout.TrackWindow(window, name, withPosition: false);
        }

        window.Place(from, height);
        Open[dialog] = window;
        var byUser = false;
        window.Closing += (_, e) => byUser = e.CloseReason == WindowCloseReason.WindowClosing && !e.Cancel;
        window.Closed += (_, _) =>
        {
            Open.Remove(dialog);
            if (byUser)
            {
                main.DialogWindowClosed(dialog);
            }
        };
        window.Opened += (_, _) =>
        {
            if (dialog is EventEditorViewModel editor)
            {
                // Only once the fields are filled: from here on a difference is the user's change.
                Dispatcher.UIThread.Post(editor.TrackChanges, DispatcherPriority.Background);
            }
        };
        window.Show();
    }

    /// <summary>
    /// As high as its content, also when that grows ("Erweitert") – but never past the screen: then it moves up, and
    /// what does not fit scrolls. Once the user resizes the window, its height stays theirs.
    /// </summary>
    internal static void FitHeight(Window window)
    {
        window.Height = double.NaN;
        window.SizeToContent = SizeToContent.Height;
        window.Opened += (_, _) => Fit();
        window.SizeChanged += (_, _) => Fit();

        void Fit()
        {
            if (window.SizeToContent != SizeToContent.Height || window.WindowState != WindowState.Normal || ScreenFit.ScreenOf(window) is not { } screen)
            {
                return;
            }

            var (area, scale) = (screen.WorkingArea, screen.Scaling);
            window.MaxHeight = Math.Max(window.MinHeight, area.Height / scale - TitleBar);
            var bottom = window.Position.Y + (int)((window.ClientSize.Height + TitleBar) * scale);
            if (bottom > area.Bottom)
            {
                window.Position = new PixelPoint(window.Position.X, Math.Max(area.Y, window.Position.Y - (bottom - area.Bottom)));
            }
        }
    }

    private void BringForward()
    {
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
    }

    // Centred over the window it comes from, several open ones a little apart, always whole on the screen.
    private void Place(Window from, double expectedHeight)
    {
        if (from.WindowState == WindowState.Minimized || (ScreenFit.ScreenOf(from) ?? from.Screens.Primary) is not { } screen)
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            return;
        }

        var (area, scale) = (screen.WorkingArea, screen.Scaling);
        var (maxWidth, maxHeight) = (area.Width / scale, area.Height / scale - TitleBar);
        Width = Math.Min(Width, maxWidth);
        if (double.IsNaN(Height))
        {
            MaxHeight = Math.Max(MinHeight, maxHeight);
        }
        else
        {
            Height = Math.Min(Height, maxHeight);
        }

        var width = (int)(Width * scale);
        var height = (int)((Math.Min(double.IsNaN(Height) ? expectedHeight : Height, maxHeight) + TitleBar) * scale);
        var center = from.Position + new PixelPoint((int)(from.ClientSize.Width * scale / 2), (int)(from.ClientSize.Height * scale / 2));
        var offset = (int)(Open.Count(o => o.Key is not EventDetailsViewModel) % 8 * 28 * scale);
        WindowStartupLocation = WindowStartupLocation.Manual;
        Position = new PixelPoint(
            Math.Clamp(center.X - width / 2 + offset, area.X, Math.Max(area.X, area.Right - width)),
            Math.Clamp(center.Y - height / 2 + offset, area.Y, Math.Max(area.Y, area.Bottom - height)));
    }

    // Name: its size is remembered; null: as high as the content.
    private static (string? Name, double Width, double Height) LayoutOf(ViewModelBase dialog) => dialog switch
    {
        EventEditorViewModel => (null, 620, 560),
        CalendarSelectionViewModel => ("window.dialog.calendars", 1060, 720),
        CalendarPrintViewModel => ("window.dialog.print", 1100, 760),
        PollsViewModel => ("window.dialog.polls", 1020, 760),
        _ => (null, 640, 480),
    };
}
