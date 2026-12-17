using Microsoft.Extensions.Logging;
using Neruna.Core.Mail;
using Neruna.Core.Security;
using static Neruna.Core.Localization.Texts;

namespace Neruna.Desktop.ViewModels;

/// <summary>"Anhang entfernen" in the reading pane and in message windows.</summary>
internal sealed partial class MailViewModel
{
    /// <param name="changed">Called with the new version of the mail (the message window shows it; the list does anyway).</param>
    private async Task OfferAttachmentRemovalAsync(ReadingPaneViewModel pane, MessageItemViewModel message, MailFolderNode folder, OpenedMessage opened,
        Func<MessageItemViewModel, Task>? changed = null)
    {
        // Encrypted mail would have to be stored decrypted; a draft is changed in the editor.
        if (!pane.HasAttachments || opened.Security.WasEncrypted || opened.Security.DecryptionError is not null || folder.Folder.Role == FolderRole.Drafts)
        {
            return;
        }

        try
        {
            if (await mail.CanRemoveAttachmentsAsync(folder.Account.Connection))
            {
                pane.OfferAttachmentRemoval(attachments => RemoveAttachmentsAsync(pane, message, folder, opened, attachments, changed));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Removing attachments is not offered");
        }
    }

    private async Task RemoveAttachmentsAsync(ReadingPaneViewModel pane, MessageItemViewModel message, MailFolderNode folder, OpenedMessage opened,
        IReadOnlyList<AttachmentViewModel> attachments, Func<MessageItemViewModel, Task>? changed)
    {
        var question = string.Join(" ", new[]
        {
            attachments.Count == 1 ? F("«{0}» wird aus der E-Mail entfernt.", attachments[0].FileName) : F("{0} Anhänge werden aus der E-Mail entfernt.", attachments.Count),
            T("Am Ende der E-Mail steht danach, was entfernt wurde."),
            opened.Security.IsSigned ? T("Die digitale Signatur geht dabei verloren.") : null,
            TrashOf(folder) is { } trash
                ? F("Das Original kommt in «{0}».", trash.Name)
                : T("Das Original wird endgültig gelöscht."),
        }.OfType<string>());
        if (!await Infrastructure.DeleteConfirmation.AskAlwaysAsync(attachments.Count == 1 ? T("Anhang entfernen") : T("Anhänge entfernen"), question, T("Entfernen")))
        {
            return;
        }

        pane.ExportStatus = T("Wird entfernt …");
        MessageItemViewModel item;
        await _serverOperations.WaitAsync();
        try
        {
            var entities = attachments.Select(a => a.Entity).ToList();
            var summary = await Task.Run(() => mail.RemoveAttachmentsAsync(folder.Account.Connection, folder.Folder, message.Summary, opened.Readable, entities));
            item = new MessageItemViewModel(summary, folder);

            // Ctrl+Z would undo something older than this.
            _undo = null;
            item = ReplaceInList(message, item, folder);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            pane.ExportStatus = F("Nicht entfernt: {0}", ex.Message);
            Report(T("Anhänge entfernen fehlgeschlagen"), ex);
            return;
        }
        finally
        {
            _serverOperations.Release();
        }

        try
        {
            await Tree.UpdateCountsAsync();
            if (changed is not null)
            {
                await changed(item);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Report(T("Nachricht konnte nicht geöffnet werden"), ex);
        }
    }

    // The new version in the place of the old one, also in a search result. A sync in between may have listed it already.
    private MessageItemViewModel ReplaceInList(MessageItemViewModel old, MessageItemViewModel item, MailFolderNode folder)
    {
        var listed = _allMessages.FirstOrDefault(m => m.Summary.RemoteId == item.Summary.RemoteId && FolderOf(m) == folder);
        var index = _allMessages.IndexOf(old);
        if (index < 0 && listed is null)
        {
            return item;
        }

        // Nothing selected: a sync in between took the open mail out of the list.
        var select = SelectedMessage == old || SelectedEntry is null;
        var messages = _allMessages.ToList();
        if (listed is not null)
        {
            item = listed;
            messages.Remove(old);
        }
        else
        {
            messages[index] = item;
        }

        _allMessages = messages;
        if (select)
        {
            SelectedMessages = [];
            RebuildEntries();
            SelectedEntry = item;
            return item;
        }

        // Another mail is open: rebuilding the list must not close it.
        var selected = SelectedEntry;
        _refreshing = true;
        try
        {
            RebuildEntries();
            SelectedEntry = selected;
        }
        finally
        {
            _refreshing = false;
        }

        return item;
    }
}
