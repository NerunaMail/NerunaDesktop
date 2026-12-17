using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Neruna.Desktop.ViewModels;
using Neruna.Desktop.Views;

namespace Neruna.Desktop.Infrastructure;

/// <summary>Opens additional windows, so view models never create views themselves.</summary>
internal interface IWindowService
{
    void ShowCompose(ComposeViewModel compose);

    /// <summary>Drafts open in their own windows (asked about when Neruna closes).</summary>
    IReadOnlyList<ComposeViewModel> OpenComposes { get; }

    void ShowMessage(MessageWindowViewModel message);

    /// <returns>The edited signature, or null when cancelled.</returns>
    Task<Neruna.Core.Mail.Signature?> ShowSignatureEditorAsync(SignatureEditorViewModel editor);

    /// <summary>An event in a window of its own (from a mail being written); true if it was saved or deleted.</summary>
    Task<bool> ShowEventEditorAsync(EventEditorViewModel editor);

    /// <summary>
    /// A contact in a window of its own beside the main window (from a mail: the mail stays readable to copy from its
    /// signature); true once saved.
    /// </summary>
    Task<bool> ShowContactEditorAsync(ContactEditorViewModel editor);

    /// <summary>"In welchen Ordner verschieben?" above the active window; null when cancelled.</summary>
    Task<MailFolderNode?> ShowFolderPickerAsync(FolderPickerViewModel picker);

    /// <summary>A scheduling poll in a window of its own (from a mail being written); true if it was saved.</summary>
    Task<bool> ShowPollEditorAsync(PollEditorViewModel editor);
}

internal sealed class WindowService(UiLayout layout) : IWindowService
{
    private readonly List<ComposeViewModel> _composes = [];

    public IReadOnlyList<ComposeViewModel> OpenComposes => _composes;

    public void ShowCompose(ComposeViewModel compose)
    {
        ArgumentNullException.ThrowIfNull(compose);
        var window = new ComposeWindow { DataContext = compose };
        _composes.Add(compose);
        window.Closed += (_, _) => _composes.Remove(compose);
        layout.TrackWindow(window, "window.compose", withPosition: false);
        compose.Closed += (_, _) => window.Close();

        // A window of its own, not owned by the main window: it would always stay in front of it.
        window.Show();
    }

    public void ShowMessage(MessageWindowViewModel message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var window = new MessageWindow { DataContext = message };
        layout.TrackWindow(window, "window.message", withPosition: false);
        message.CloseRequested += (_, _) => window.Close();

        // Not owned by the main window: an opened mail can stay open beside it while other mails are worked on.
        window.Show();
    }

    public async Task<bool> ShowEventEditorAsync(EventEditorViewModel editor)
    {
        ArgumentNullException.ThrowIfNull(editor);
        var changed = false;
        // Above the window the mail is written in (the main window or its own); the icon comes from there.
        var lifetime = Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
        var owner = lifetime?.Windows.FirstOrDefault(w => w.IsActive) ?? lifetime?.MainWindow;
        var window = new Window
        {
            Title = Neruna.Core.Localization.Texts.T("Termin"),
            Icon = owner?.Icon,
            Width = 620,
            MinWidth = 480,
            MinHeight = 240,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new EventEditorView { DataContext = editor },
        };
        DialogWindow.FitHeight(window);
        layout.TrackFittedWindow(window, DialogWindow.EventWindow);
        window.Bind(Window.BackgroundProperty, window.GetResourceObservable("PaneBackgroundBrush"));
        editor.Finished += (_, saved) =>
        {
            changed = saved;
            window.Close();
        };

        await ShowBesideAsync(window, owner);
        return changed;
    }

    // Not modal: the mail it belongs to can still be read and copied from. Owned, so it stays in front of it.
    private static async Task ShowBesideAsync(Window window, Window? owner)
    {
        DialogKeys.Attach(window);
        var closed = new TaskCompletionSource();
        window.Closed += (_, _) => closed.TrySetResult();
        if (owner is not null)
        {
            window.Show(owner);
        }
        else
        {
            window.Show();
        }

        await closed.Task;
    }

    public async Task<bool> ShowContactEditorAsync(ContactEditorViewModel editor)
    {
        ArgumentNullException.ThrowIfNull(editor);
        var saved = false;
        var lifetime = Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
        var owner = lifetime?.Windows.FirstOrDefault(w => w.IsActive) ?? lifetime?.MainWindow;
        var window = new Window
        {
            Title = editor.Heading,
            Icon = owner?.Icon,
            Width = 640,
            Height = 780,
            MinWidth = 480,
            MinHeight = 420,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new ScrollViewer { Content = new ContactEditorView { DataContext = editor, Margin = new Avalonia.Thickness(24, 18) } },
        };
        window.Bind(Window.BackgroundProperty, window.GetResourceObservable("PaneBackgroundBrush"));
        editor.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ContactEditorViewModel.Heading))
            {
                window.Title = editor.Heading;
            }
        };
        editor.Finished += (_, changed) =>
        {
            saved = changed;
            window.Close();
        };

        // Not modal: the mail beside it can still be read, scrolled and copied from. Owned, so it stays in front.
        OpenContactWindow = window;
        var closed = new TaskCompletionSource();
        window.Closed += (_, _) =>
        {
            OpenContactWindow = null;
            closed.TrySetResult();
        };
        if (owner is not null)
        {
            window.Show(owner);
        }
        else
        {
            window.Show();
        }

        await closed.Task;
        return saved;
    }

    /// <summary>The contact window on screen, if any (the snapshot tool photographs it).</summary>
    public static Window? OpenContactWindow { get; private set; }

    public async Task<bool> ShowPollEditorAsync(PollEditorViewModel editor)
    {
        ArgumentNullException.ThrowIfNull(editor);
        var saved = false;
        var lifetime = Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
        var owner = lifetime?.Windows.FirstOrDefault(w => w.IsActive) ?? lifetime?.MainWindow;
        var window = new Window
        {
            Title = Neruna.Core.Localization.Texts.T("Terminumfrage"),
            Icon = owner?.Icon,
            Width = 800,
            Height = 800,
            MinWidth = 640,
            MinHeight = 420,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new ScrollViewer { Content = new PollEditorView { DataContext = editor, Margin = new Avalonia.Thickness(24, 18) } },
        };
        window.Bind(Window.BackgroundProperty, window.GetResourceObservable("PaneBackgroundBrush"));
        editor.Finished += (_, ok) =>
        {
            saved = ok;
            window.Close();
        };

        await ShowBesideAsync(window, owner);
        return saved;
    }

    public async Task<MailFolderNode?> ShowFolderPickerAsync(FolderPickerViewModel picker)
    {
        ArgumentNullException.ThrowIfNull(picker);
        MailFolderNode? result = null;
        // Above the window the quick action ran in (the main window or a message window).
        var lifetime = Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
        var owner = lifetime?.Windows.FirstOrDefault(w => w.IsActive) ?? lifetime?.MainWindow;
        var window = new Window
        {
            Title = picker.Title,
            Icon = owner?.Icon,
            Width = 600,
            Height = 600,
            MinWidth = 340,
            MinHeight = 320,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new FolderPickerView { DataContext = picker, Margin = new Avalonia.Thickness(20, 16) },
        };
        window.Bind(Window.BackgroundProperty, window.GetResourceObservable("PaneBackgroundBrush"));
        picker.Finished += (_, folder) =>
        {
            result = folder;
            window.Close();
        };

        if (owner is not null)
        {
            await window.ShowDialog(owner);
        }
        else
        {
            var closed = new TaskCompletionSource();
            window.Closed += (_, _) => closed.TrySetResult();
            window.Show();
            await closed.Task;
        }

        return result;
    }

    public async Task<Neruna.Core.Mail.Signature?> ShowSignatureEditorAsync(SignatureEditorViewModel editor)
    {
        ArgumentNullException.ThrowIfNull(editor);
        Neruna.Core.Mail.Signature? result = null;
        var window = new SignatureEditorWindow { DataContext = editor };
        editor.Finished += (_, saved) =>
        {
            result = saved;
            window.Close();
        };

        if ((Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow is Window owner)
        {
            await window.ShowDialog(owner);
        }
        else
        {
            var closed = new TaskCompletionSource();
            window.Closed += (_, _) => closed.TrySetResult();
            window.Show();
            await closed.Task;
        }

        return result;
    }
}
