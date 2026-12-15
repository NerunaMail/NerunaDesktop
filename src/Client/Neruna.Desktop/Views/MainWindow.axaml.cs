using Avalonia.Controls;
using Neruna.Desktop.ViewModels;
using static Neruna.Core.Localization.Texts;

namespace Neruna.Desktop.Views;

internal sealed partial class MainWindow : Window
{
    private bool _mayClose;

    private bool _restartForUpdate;

    public MainWindow()
    {
        InitializeComponent();
        // The usual keys on every page: Ctrl+F (or Ctrl+E) into the page's search field, Ctrl+N its "Neu" – also when
        // the focus is still on the navigation. Pages mark these with the classes "pageSearch" and "pageNew".
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Handled || e.KeyModifiers != Avalonia.Input.KeyModifiers.Control || DataContext is MainWindowViewModel { Overlay: not null })
            {
                return;
            }

            if (e.Key is Avalonia.Input.Key.F or Avalonia.Input.Key.E && FindOnPage<TextBox>("pageSearch") is { } search)
            {
                search.Focus();
                search.SelectAll();
                e.Handled = true;
            }
            else if (e.Key == Avalonia.Input.Key.N && FindOnPage<Button>("pageNew") is { Command: { } command } button && command.CanExecute(button.CommandParameter))
            {
                command.Execute(button.CommandParameter);
                e.Handled = true;
            }
        });
        // A dialog over the page (account setup, contact, subscription): Tab goes through its fields only. When the focus
        // is still behind it (on the button that opened it, or on one its step hid), Tab goes to its first field.
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Avalonia.Input.Key.Tab || e.KeyModifiers is not (Avalonia.Input.KeyModifiers.None or Avalonia.Input.KeyModifiers.Shift)
                || !OverlayHost.IsVisible)
            {
                return;
            }

            var focused = FocusManager?.GetFocusedElement() as Avalonia.Visual;
            if (focused is not null && focused.IsEffectivelyVisible && Avalonia.VisualTree.VisualExtensions.IsVisualAncestorOf(OverlayHost, focused))
            {
                return;
            }

            var stops = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(OverlayHost).OfType<Avalonia.Input.InputElement>()
                .Where(c => c.Focusable && c.IsEffectivelyVisible && c.IsEffectivelyEnabled && Avalonia.Input.KeyboardNavigation.GetIsTabStop(c))
                .ToList();
            if (stops.Count > 0)
            {
                (e.KeyModifiers == Avalonia.Input.KeyModifiers.Shift ? stops[^1] : stops[0]).Focus(Avalonia.Input.NavigationMethod.Tab);
                e.Handled = true;
            }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        DataContextChanged += (_, _) =>
        {
            if (DataContext is MainWindowViewModel vm)
            {
                // "Jetzt neu starten": close as usual (drafts are asked about), then install and start again.
                Activated += (_, _) => vm.UpdateChatActive();
                Activated += async (_, _) => await vm.RefreshClosedProfilesAsync();
                Deactivated += (_, _) => vm.UpdateChatActive();
                PropertyChanged += (_, e) =>
                {
                    if (e.Property == WindowStateProperty)
                    {
                        vm.UpdateChatActive();
                    }
                };
                vm.SettingsPage.Updates.RestartRequested += (_, _) =>
                {
                    _restartForUpdate = true;
                    Close();
                };
            }
        };
        Closed += (_, _) =>
        {
            if (_restartForUpdate && DataContext is MainWindowViewModel vm)
            {
                vm.SettingsPage.Updates.ApplyAndRestart();
            }
        };
    }

    private void OnAutoReplyMore(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        // Which account – before the list closes: closing detaches it, and with it the row it belonged to.
        var row = (sender as Control)?.DataContext as AutoReplyAccountViewModel;
        AutoReplyButton.Flyout?.Hide();
        if (row is not null)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() => row.MoreOptionsCommand.Execute(null));
        }
    }

    // Open drafts with unsaved changes: ask first (Speichern / Nicht speichern / Abbrechen).
    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_mayClose || e.Cancel || DataContext is not MainWindowViewModel vm || (vm.MailPage.UnsavedDrafts.Count == 0 && vm.UnsavedEvents.Count == 0))
        {
            return;
        }

        e.Cancel = true;
        if (await AskAboutEventsAsync(vm) && await vm.PrepareCloseAsync(AskAsync))
        {
            _mayClose = true;
            Close();
        }
        else
        {
            _restartForUpdate = false;
        }
    }

    // Events still open in their windows with changes: quitting would lose them.
    private async Task<bool> AskAboutEventsAsync(MainWindowViewModel vm)
    {
        foreach (var editor in vm.UnsavedEvents)
        {
            if (!await ChoiceDialog.ShowAsync(this, T("Neruna beenden"), F("Der Termin «{0}» ist noch offen und nicht gespeichert. Trotzdem beenden?", string.IsNullOrWhiteSpace(editor.Title) ? T("(ohne Titel)") : editor.Title.Trim()),
                    (T("Nicht speichern"), true, false), (T("Abbrechen"), false, true)))
            {
                vm.ActivateDialog(editor);
                return false;
            }
        }

        return true;
    }

    private async Task<CloseChoice> AskAsync(IReadOnlyList<string> titles)
    {
        var message = titles.Count == 1
            ? F("Der Entwurf «{0}» hat ungespeicherte Änderungen. Vor dem Beenden speichern?", titles[0])
            : F("{0} Entwürfe haben ungespeicherte Änderungen: {1}. Vor dem Beenden speichern?", titles.Count, string.Join(", ", titles.Select(t => "«" + t + "»")));
        return await ChoiceDialog.ShowAsync(this, T("Neruna beenden"), message,
            (T("Speichern"), CloseChoice.Save, true), (T("Nicht speichern"), CloseChoice.Discard, false), (T("Abbrechen"), CloseChoice.Cancel, false));
    }

    // The first visible control with this class on the page shown (not in a dialog over it).
    private T? FindOnPage<T>(string className) where T : Control =>
        Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(this).OfType<T>()
            .FirstOrDefault(c => c.Classes.Contains(className) && c.IsEffectivelyVisible && c.IsEffectivelyEnabled);
}
