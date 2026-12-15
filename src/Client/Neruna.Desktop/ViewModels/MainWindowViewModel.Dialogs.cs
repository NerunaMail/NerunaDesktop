using Neruna.Core.Calendar;

namespace Neruna.Desktop.ViewModels;

/// <summary>
/// The calendar's dialogs (event, calendars, print, subscription, import, polls) in windows of their own: the main
/// window stays usable, e.g. to read a mail while filling in an event.
/// </summary>
internal sealed partial class MainWindowViewModel
{
    private readonly List<ViewModelBase> _dialogs = [];

    /// <summary>Show this dialog in a window.</summary>
    public event EventHandler<ViewModelBase>? DialogOpened;

    /// <summary>Bring the window of this dialog to the front.</summary>
    public event EventHandler<ViewModelBase>? DialogActivated;

    /// <summary>Close the window of this dialog.</summary>
    public event EventHandler<ViewModelBase>? DialogClosed;

    /// <summary>The dialogs open in their own windows, the newest last.</summary>
    public IReadOnlyList<ViewModelBase> Dialogs => _dialogs;

    /// <summary>Events being edited with changes not saved yet (asked about when Neruna closes).</summary>
    public IReadOnlyList<EventEditorViewModel> UnsavedEvents => [.. _dialogs.OfType<EventEditorViewModel>().Where(e => e.HasChanges)];

    public void OpenDialog(ViewModelBase dialog)
    {
        _dialogs.Add(dialog);
        DialogOpened?.Invoke(this, dialog);
    }

    public void ActivateDialog(ViewModelBase dialog) => DialogActivated?.Invoke(this, dialog);

    public void CloseDialog(ViewModelBase dialog)
    {
        if (_dialogs.Remove(dialog))
        {
            DialogClosed?.Invoke(this, dialog);
        }
    }

    /// <summary>From the window when the user closed it: like "Abbrechen" (nothing to do if the dialog closed it itself).</summary>
    public void DialogWindowClosed(ViewModelBase dialog)
    {
        if (_dialogs.Contains(dialog))
        {
            (dialog as IWindowDialog)?.CancelCommand.Execute(null);
            _dialogs.Remove(dialog);
        }
    }

    // Already open (e.g. "Kalender verwalten" clicked again): that window comes forward instead of a second one.
    private bool ShowOpenDialog<T>() where T : ViewModelBase
    {
        if (_dialogs.OfType<T>().FirstOrDefault() is not { } open)
        {
            return false;
        }

        ActivateDialog(open);
        return true;
    }

    private void ShowEventEditor(EventEditorViewModel editor)
    {
        // The same event twice would end in a conflict with oneself.
        if (editor.Existing is { } existing
            && _dialogs.OfType<EventEditorViewModel>().FirstOrDefault(e => e.Existing is { } other && other.RemoteId == existing.RemoteId
                && CalendarController.CalendarKey(other.Calendar) == CalendarController.CalendarKey(existing.Calendar) && e.Occurrence == editor.Occurrence) is { } open)
        {
            ActivateDialog(open);
            return;
        }

        editor.Finished += (_, changed) => EventDialogFinished(editor, changed, editor.ResultMessage);
        OpenDialog(editor);
    }

    // One event to read at a time: clicking the next one replaces it.
    private void ShowEventDetails(EventDetailsViewModel details)
    {
        var before = _dialogs.OfType<EventDetailsViewModel>().ToList();
        details.Finished += (_, changed) => EventDialogFinished(details, changed, null);
        OpenDialog(details);
        before.ForEach(CloseDialog);
    }

    private void EventDialogFinished(ViewModelBase dialog, bool changed, string? message)
    {
        CloseDialog(dialog);
        if (changed)
        {
            _ = CalendarChangedAsync();
            StatusText = message ?? Neruna.Core.Localization.Texts.F("Gespeichert um {0:t}", DateTime.Now);
        }
    }

    /// <summary>
    /// An event from elsewhere (agenda beside the mail, reminder): its window opens, the main window stays where it is.
    /// A task is shown on its page.
    /// </summary>
    private async Task OpenOccurrenceAsync(CalendarOccurrence occurrence)
    {
        // Calendars not loaded since the start or the last sync: the editor needs them.
        await RefreshIfStaleAsync(CalendarPage);
        await CalendarPage.OpenOccurrenceAsync(occurrence);
    }
}
