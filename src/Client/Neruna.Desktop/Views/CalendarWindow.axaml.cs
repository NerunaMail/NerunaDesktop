using Avalonia.Controls;
using Avalonia.Threading;
using Neruna.Desktop.Infrastructure;
using Neruna.Desktop.ViewModels;

namespace Neruna.Desktop.Views;

/// <summary>The calendar in a window of its own (see <see cref="MainWindowViewModel.IsCalendarDetached"/>).</summary>
internal sealed partial class CalendarWindow : Window
{
    public CalendarWindow() => InitializeComponent();

    /// <summary>The calendar window while it is open.</summary>
    internal static CalendarWindow? Current { get; private set; }

    /// <summary>Opens, brings forward and closes the calendar window as the main window asks.</summary>
    public static void Attach(MainWindowViewModel main, UiLayout layout, Window owner)
    {
        // At the start the calendar window waits until the main window is drawn and the start work is done: opened
        // alongside it, on Windows it could stay black until moved back and out again.
        var ownerReady = owner.IsVisible; // attached to a window already open: nothing to wait for
        Action? waiting = null;
        void Ready()
        {
            if (ownerReady)
            {
                return;
            }

            ownerReady = true;
            var open = waiting;
            waiting = null;
            open?.Invoke();
        }

        owner.Opened += (_, _) =>
        {
            owner.RequestAnimationFrame(_ => Dispatcher.UIThread.Post(Ready, DispatcherPriority.ApplicationIdle));
            // A main window started minimized draws no frame: then after a moment anyway.
            DispatcherTimer.RunOnce(Ready, TimeSpan.FromSeconds(3));
        };

        main.CalendarWindowRequested += (_, _) =>
        {
            if (!ownerReady)
            {
                waiting = Open;
                return;
            }

            Open();
        };
        main.CalendarWindowCloseRequested += async (_, _) =>
        {
            if (waiting is not null)
            {
                waiting = null;
                await main.CalendarWindowClosedAsync(byUser: true);
                return;
            }

            Current?.Close();
        };

        void Open()
        {
            if (Current is { } open)
            {
                if (open.WindowState == WindowState.Minimized)
                {
                    open.WindowState = WindowState.Normal;
                }

                open.Activate();
                return;
            }

            // "Neruna – Kalender" (with another profile: its name too, as in the main window).
            var window = new CalendarWindow { DataContext = main, Title = $"{owner.Title} – {Neruna.Core.Localization.Texts.T("Kalender")}" };
            Current = window;
            layout.TrackWindow(window, "window.calendar", withPosition: true);
            main.IsCalendarWindowActive = () => window.IsActive;
            var byUser = false;
            window.Closing += (_, e) => byUser = e.CloseReason == WindowCloseReason.WindowClosing && !e.Cancel;
            window.Closed += async (_, _) =>
            {
                Current = null;
                main.IsCalendarWindowActive = null;
                await main.CalendarWindowClosedAsync(byUser);
            };

            // Not owned by the main window: it may lie behind it, on another screen.
            window.Show();
        }
    }
}
