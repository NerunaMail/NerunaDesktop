using System.Collections.ObjectModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using MimeKit;
using Neruna.Core;
using Neruna.Core.Accounts;
using Neruna.Core.Calendar;
using Neruna.Core.Contacts;
using Neruna.Core.Mail;
using Neruna.Core.Privacy;
using Neruna.Core.Security;
using Neruna.Desktop.Infrastructure;
using static Neruna.Core.Localization.Texts;

namespace Neruna.Desktop.ViewModels;

/// <summary>Classic three panes: folder tree, message list grouped by date, reading pane (or inline compose).</summary>
internal sealed partial class MailViewModel(
    MailController mail,
    IAccountStore accounts,
    IFileService files,
    SecureMimeService secureMime,
    ISettingsStore settings,
    SignatureService signatures,
    IWindowService windows,
    IHttpClientFactory httpClients,
    InvitationService invitations,
    CalendarController calendar,
    UiPreferences preferences,
    RecipientDirectory recipients,
    TextTemplateService textTemplates,
    AgendaViewModel agenda,
    Neruna.Core.Ai.AiController ai,
    QuickActionService quickActions,
    QuickActionSuggestions suggestions,
    MailSearchIndexer searchIndex,
    PrivacyService privacy,
    Neruna.Core.Workspaces.WorkspaceService workspaces,
    Neruna.Core.Meetings.MeetingController meetings,
    PdfProtectionService pdfSecurity,
    AttachmentReminderService attachmentReminder,
    AddressCollector addressCollector,
    MailTagService tagService,
    CalendarCategoryService categories,
    Neruna.Core.Notes.NoteController notes,
    Neruna.Core.Cloud.SchedulingPolls polls,
    ILogger<MailViewModel> logger) : ViewModelBase, IDisposable, IMailSearchHost, IAttachmentActions
{
    /// <summary>"Notiz": a new note about the open message (the shell opens the notes page).</summary>
    public event EventHandler<MessageSummary>? NoteRequested;

    /// <summary>The notes about the open message (by its Message-ID): the shell shows them on the notes page.</summary>
    public event EventHandler<IReadOnlyList<Neruna.Core.Notes.Note>>? NotesRequested;

    private IReadOnlyList<Neruna.Core.Notes.Note> _linkedNotes = [];

    /// <summary>"2 Notizen" in the message actions, when notes link to the open message.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLinkedNotes))]
    public partial string? LinkedNotesText { get; set; }

    public bool HasLinkedNotes => LinkedNotesText is not null;

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void NewNote()
    {
        if (SelectedMessage is { } message)
        {
            NoteRequested?.Invoke(this, message.Summary);
        }
    }

    [RelayCommand]
    private void ShowNotes() => NotesRequested?.Invoke(this, _linkedNotes);

    private async Task LoadLinkedNotesAsync(MessageSummary summary)
    {
        var found = summary.MessageId is { Length: > 0 } id ? await notes.FindLinkedAsync([Neruna.Core.Notes.NoteLinks.MailKey(id)]) : [];
        if (SelectedMessage?.Summary != summary)
        {
            return;
        }

        _linkedNotes = found;
        LinkedNotesText = found.Count switch { 0 => null, 1 => T("1 Notiz"), _ => F("{0} Notizen", found.Count) };
    }

    /// <summary>Notes were changed: the count for the open message again.</summary>
    public Task RefreshLinkedNotesAsync() => SelectedMessage is { } message ? LoadLinkedNotesAsync(message.Summary) : Task.CompletedTask;

    /// <summary>An AI provider is connected (Settings → KI): the AI functions show.</summary>
    public bool AiAvailable => ai.IsConnected;

    /// <summary>At start: whether AI is connected; the toolbar follows later changes.</summary>
    public async Task LoadAiAsync()
    {
        // Also at start, once: attachments the index found in encrypted mail show in the list at once.
        searchIndex.AttachmentsFound += (_, found) => Avalonia.Threading.Dispatcher.UIThread.Post(() => ShowFoundAttachments(found.Folder, found.RemoteId));
        ai.Changed += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            OnPropertyChanged(nameof(AiAvailable));
            SummarizeCommand.NotifyCanExecuteChanged();
            OfferAiCheck(ReadingPane);
        });
        await ai.LoadAsync();
    }

    /// <summary>"Zusammenfassen": the open message, summarised by the connected AI above it.</summary>
    [RelayCommand(CanExecute = nameof(CanSummarize))]
    private async Task SummarizeAsync()
    {
        if (ReadingPane is not { Message: not null } pane)
        {
            return;
        }

        // The whole mail goes to the AI (a selection in the reading pane is not used): asked first, unless turned off.
        pane.Summary?.Cancel();
        pane.Summary = null;
        if (ai.ConfirmWholeMail && !await pane.ConfirmSummaryAsync(F("Zum Zusammenfassen sendet Neruna die ganze E-Mail an {0} – Absender, Betreff und den kompletten Text.", ai.ProviderName ?? T("KI"))))
        {
            return;
        }

        var summary = new AiSummaryViewModel(() => pane.Summary = null);
        pane.Summary = summary;
        await summary.RunAsync(ai.SummarizeAsync(pane.Subject, pane.From, pane.PlainText));
    }

    private bool CanSummarize() => ai.IsConnected && ReadingPane is { Message: not null, HasBody: true };

    // "Mit KI prüfen" in the security check, while an AI is connected.
    private void OfferAiCheck(ReadingPaneViewModel? pane)
    {
        if (pane is null)
        {
            return;
        }

        pane.AiCheckRunner = p => ai.CheckMailAsync(p.HeadersText, p.Subject, p.PlainText, p.Links);
        pane.AiProviderName = ai.IsConnected ? ai.ProviderName ?? "KI" : null;
    }

    // A summary still being written belongs to its message: it stops when another one opens.
    partial void OnReadingPaneChanged(ReadingPaneViewModel? oldValue, ReadingPaneViewModel? newValue)
    {
        oldValue?.Summary?.Cancel();
        oldValue?.AiCheck?.Cancel();
        if (newValue is not null)
        {
            newValue.AttachmentActions = this;
            OfferAiCheck(newValue);
        }

        _ = ShowQuickActionsAsync(newValue);
    }

    /// <summary>Drafts with changes not yet stored – in the reading pane or in their own windows.</summary>
    public IReadOnlyList<ComposeViewModel> UnsavedDrafts =>
        [.. new[] { Compose }.Concat(windows.OpenComposes).OfType<ComposeViewModel>().Distinct().Where(c => !c.IsFinished && c.IsDirty)];

    /// <summary>"Tagesansicht": the next appointments beside the mail.</summary>
    public AgendaViewModel Agenda => agenda;

    /// <summary>Display preferences (toolbar with or without text).</summary>
    public UiPreferences Preferences => preferences;

    /// <summary>The message actions above the reading pane: a message is selected and no draft is open there.</summary>
    public bool ShowMessageActions => HasSelection && Compose is null;

    // The invitation bar of the open message; kept when the pane is rebuilt (remote images allowed).
    private (string RemoteId, InvitationBannerViewModel Banner)? _invitation;

    /// <summary>An answer or cancellation changed the calendar (the calendar page and reminders reload).</summary>
    public event EventHandler? CalendarChanged;

    private readonly HttpClient _imageClient = httpClients.CreateClient("neruna");
    private List<MessageItemViewModel> _allMessages = [];
    private CancellationTokenSource? _readingCts;
    private OpenedMessage? _opened;

    // Messages opened (loaded and, for S/MIME, checked and decrypted) shortly before or ahead of time: switching
    // between mails in the list shows them without that wait. In memory only – decrypted content never goes to disk.
    private const int PreparedCapacity = 24;
    private const long PrefetchMaxSize = 5 * 1024 * 1024;
    private readonly LinkedList<(string Key, Task<OpenedMessage> Task)> _prepared = new();
    private CancellationTokenSource? _prefetchAroundCts;
    private CancellationTokenSource? _prefetchVisibleCts;
    private bool _watchesCertificates;

    /// <summary>How long a message must stay open before it counts as read in <see cref="MarkAsReadMode.AfterDelay"/>.</summary>
    public static TimeSpan ReadDelay { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Raised with a short user-facing message (errors, confirmations) for the status bar.</summary>
    public event EventHandler<string>? StatusMessage;

    private MailFolderTreeViewModel? _tree;

    /// <summary>The folder tree: accounts, folders, "Favoriten"; choosing a folder opens it here.</summary>
    public MailFolderTreeViewModel Tree
    {
        get
        {
            if (_tree is null)
            {
                _tree = new MailFolderTreeViewModel(accounts, mail, settings, workspaces);
                _tree.FolderSelected += (_, folder) =>
                {
                    if (folder != CurrentFolder)
                    {
                        var select = _revealMessage;
                        _revealMessage = null;
                        _ = OpenFolderAsync(folder, select);
                    }
                };
            }

            return _tree;
        }
    }

    public ObservableCollection<MailAccountNode> Accounts => Tree.Accounts;

    /// <summary>Flat list of date-group headers and messages, rendered by one ListBox.</summary>
    public ObservableCollection<MessageListEntry> Entries { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedMessage), nameof(HasSelection), nameof(ShowMessageActions), nameof(IsDraftsFolder), nameof(IsSentFolder))]
    [NotifyCanExecuteChangedFor(nameof(DeleteCommand), nameof(ArchiveCommand), nameof(ToggleFlagCommand), nameof(ToggleReadCommand), nameof(MarkReadCommand), nameof(MarkUnreadCommand), nameof(EditDraftCommand), nameof(OpenAsDraftCommand), nameof(ForwardAsAttachmentCommand), nameof(SaveAsEmlCommand), nameof(PrintCommand), nameof(NewNoteCommand), nameof(MoveToChosenFolderCommand), nameof(CopyToChosenFolderCommand))]
    public partial MessageListEntry? SelectedEntry { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDraftsFolder), nameof(IsSentFolder), nameof(FromColumnTitle))]
    [NotifyCanExecuteChangedFor(nameof(EditDraftCommand), nameof(OpenAsDraftCommand))]
    public partial MailFolderNode? CurrentFolder { get; set; }

    /// <summary>Head of the table column: in "Gesendet" and "Entwürfe" the list shows the recipients.</summary>
    public string FromColumnTitle => MessageItemViewModel.ShowsRecipients(CurrentFolder) ? T("An") : T("Von");

    /// <summary>In "Entwürfe" a message opens for editing ("Bearbeiten", double-click).</summary>
    public bool IsDraftsFolder => (SelectedMessage?.Folder ?? CurrentFolder)?.Folder.Role == FolderRole.Drafts;

    /// <summary>In "Gesendet" a message can be opened again as a new draft ("Als Entwurf öffnen").</summary>
    public bool IsSentFolder => (SelectedMessage?.Folder ?? CurrentFolder)?.Folder.Role == FolderRole.Sent;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RightPane))]
    [NotifyCanExecuteChangedFor(nameof(ReplyCommand), nameof(ReplyAllCommand), nameof(ForwardCommand), nameof(SummarizeCommand))]
    public partial ReadingPaneViewModel? ReadingPane { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RightPane), nameof(ShowMessageActions))]
    public partial ComposeViewModel? Compose { get; set; }

    /// <summary>What the right-hand pane shows: an open draft wins over the selected message.</summary>
    public ViewModelBase? RightPane => (ViewModelBase?)Compose ?? ReadingPane;

    [ObservableProperty]
    public partial string SearchText { get; set; } = string.Empty;

    public MessageItemViewModel? SelectedMessage => SelectedEntry as MessageItemViewModel;

    public bool HasSelection => SelectedMessage is not null;

    public bool HasMessages => Entries.Count > 0;

    private MailAccountNode? CurrentAccount => SelectedMessage?.Folder?.Account ?? CurrentFolder?.Account ?? Accounts.FirstOrDefault();

    // The folder a message is in: its own (search results), otherwise the open folder.
    private MailFolderNode? FolderOf(MessageItemViewModel message) => message.Folder ?? CurrentFolder;

    /// <summary>The messages as they are, e.g. to attach them to a mail being written (dragged there from the list).</summary>
    public async Task<IReadOnlyList<MimeKit.MimeMessage>> LoadMessagesAsync(IEnumerable<MessageItemViewModel> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var result = new List<MimeKit.MimeMessage>();
        foreach (var message in messages)
        {
            if (FolderOf(message) is { } folder)
            {
                result.Add(await mail.GetMessageAsync(folder.Account.Connection, folder.Folder, message.Summary.RemoteId));
            }
        }

        return result;
    }

    public void Dispose()
    {
        _readingCts?.Dispose();
        foreach (var prefetch in new[] { _prefetchAroundCts, _prefetchVisibleCts })
        {
            prefetch?.Cancel();
            prefetch?.Dispose();
        }

        _search?.Dispose();
    }

    /// <summary>Cards or table, the table's columns and the sorting (the "⋮" menu beside the folder name).</summary>
    public MailListLayout ListLayout => _listLayout ??= CreateListLayout();

    private MailListLayout? _listLayout;
    private bool _listLayoutLoaded;

    private MailListLayout CreateListLayout()
    {
        var layout = new MailListLayout(settings);
        // Sorted anew: the open message stays open (no reload of the reading pane).
        layout.SortChanged += (_, _) =>
        {
            var open = SelectedEntry;
            _refreshing = true;
            try
            {
                RebuildEntries();
                SelectedEntry = open is not null && Entries.Contains(open) ? open : null;
            }
            finally
            {
                _refreshing = false;
            }
        };
        return layout;
    }

    [RelayCommand]
    private void ShowAsCards() => ListLayout.IsTable = false;

    [RelayCommand]
    private void ShowAsTable() => ListLayout.IsTable = true;

    [RelayCommand]
    private void SortBy(MailSort sort) => ListLayout.SortBy(sort);

    // A checkable menu item does not tick itself: the click turns the order around.
    [RelayCommand]
    private void ToggleDescending() => ListLayout.Descending = !ListLayout.Descending;

    [RelayCommand]
    private void PlacePane(ReadingPanePosition position)
    {
        ListLayout.Pane = position;
        if (position == ReadingPanePosition.None)
        {
            ReadingPane = null; // nothing shows it now; a double-click opens the mail in its window
        }
        else if (SelectedMessage is { } open)
        {
            _ = LeaveComposeThenOpenAsync(open);
        }
    }

    public async Task ReloadAsync()
    {
        if (!_listLayoutLoaded)
        {
            _listLayoutLoaded = true;
            await ListLayout.LoadAsync();
        }

        var selectedFolder = CurrentFolder?.Folder;
        // At the start: the folder open last time.
        var lastFolder = selectedFolder is null ? await settings.GetAsync(SettingKeys.LastMailFolder) : null;
        var selectedMessage = SelectedMessage?.Summary.RemoteId;
        await Tree.LoadAsync();
        ShowAutoReplyBadges(_autoReplyBadges); // the tree was built anew
        var allFolders = Accounts.SelectMany(a => a.AllFolders()).ToList();
        var folderToSelect = allFolders.FirstOrDefault(f => selectedFolder is not null && f.Folder.ConnectionId == selectedFolder.ConnectionId && f.Folder.RemoteId == selectedFolder.RemoteId)
                             ?? allFolders.FirstOrDefault(f => lastFolder is not null && FolderKey(f.Folder) == lastFolder)
                             ?? allFolders.FirstOrDefault(f => f.Folder.Role == FolderRole.Inbox);

        if (folderToSelect is null)
        {
            CurrentFolder = null;
            _allMessages = [];
            RebuildEntries();
            ReadingPane = null;
            return;
        }

        // The new tree node is the folder already open: selecting it must not load (and sync) it a second time.
        CurrentFolder = folderToSelect;
        Tree.SelectedTreeItem = folderToSelect;
        await LoadFolderAsync(folderToSelect, selectedMessage);
    }

    // Set while the list is rebuilt in place: the selection is restored, not newly chosen by the user.
    private bool _refreshing;

    // A message to select once the folder being opened has loaded (notification click).
    private string? _revealMessage;

    partial void OnSelectedEntryChanged(MessageListEntry? value)
    {
        // Without a reading pane, selecting only selects (a double-click opens the mail in its own window).
        if (!_refreshing && value is MessageItemViewModel message && ListLayout.Pane != ReadingPanePosition.None)
        {
            _ = LeaveComposeThenOpenAsync(message);
        }
    }

    /// <summary>The list shows only unread messages (the closed envelope beside the search).</summary>
    [ObservableProperty]
    public partial bool ShowUnreadOnly { get; set; }

    partial void OnShowUnreadOnlyChanged(bool value)
    {
        // Filtering keeps the open message open (no reload of the reading pane).
        var open = SelectedEntry;
        _refreshing = true;
        try
        {
            RebuildEntries();
            SelectedEntry = open is not null && Entries.Contains(open) ? open : null;
        }
        finally
        {
            _refreshing = false;
        }
    }

    // ---- Folder menu: all read, empty ---------------------------------------------------------------------------

    /// <summary>"Alle als gelesen markieren": on the server, also mail not loaded yet.</summary>
    [RelayCommand]
    private async Task MarkFolderReadAsync(MailFolderNode folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        try
        {
            await Task.Run(() => mail.MarkAllReadAsync(folder.Account.Connection, folder.Folder));
            folder.UnreadCount = 0;
            if (CurrentFolder == folder)
            {
                foreach (var message in _allMessages)
                {
                    message.IsUnread = false;
                }

                await RefreshCurrentFolderAsync();
            }

            StatusMessage?.Invoke(this, F("«{0}»: alle als gelesen markiert.", folder.Name));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Report(T("Als gelesen markieren fehlgeschlagen"), ex);
        }
    }

    // ── Folders: new, rename, delete (context menu of the folder tree) ──

    /// <summary>"Neuer Ordner …": under a folder, or at the top of an account (its name in the tree).</summary>
    [RelayCommand]
    private async Task NewFolderAsync(object? node)
    {
        var (account, parent) = node switch
        {
            MailFolderNode folder => (folder.Account, folder),
            MailAccountNode root => (root, null),
            _ => ((MailAccountNode?)null, (MailFolderNode?)null),
        };
        if (account is null)
        {
            return;
        }

        var forbidden = await mail.GetForbiddenFolderCharactersAsync(account.Connection);
        var siblings = (parent?.Children ?? account.Folders).Select(f => f.Folder.Name).ToList();
        var name = await Views.InputDialog.ShowInFrontAsync(T("Neuer Ordner"),
            parent is null ? F("Name des neuen Ordners in «{0}»:", account.Title) : F("Name des neuen Ordners in «{0}»:", parent.Name),
            string.Empty, T("Erstellen"), n => FolderNames.Problem(n, forbidden, siblings));
        if (name is null)
        {
            return;
        }

        try
        {
            await Task.Run(() => mail.CreateFolderAsync(account.Connection, name, parent?.Folder));
            StatusMessage?.Invoke(this, F("Ordner «{0}» erstellt.", name));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Report(F("Ordner «{0}» erstellen fehlgeschlagen", name), ex);
        }
    }

    [RelayCommand]
    private async Task RenameFolderAsync(MailFolderNode? folder)
    {
        if (folder is not { CanManage: true })
        {
            return;
        }

        var forbidden = await mail.GetForbiddenFolderCharactersAsync(folder.Account.Connection);
        var parent = folder.Account.AllFolders().FirstOrDefault(f => f.Children.Contains(folder));
        var siblings = (parent?.Children ?? folder.Account.Folders).Where(f => f != folder).Select(f => f.Folder.Name).ToList();
        var name = await Views.InputDialog.ShowInFrontAsync(T("Ordner umbenennen"), F("Neuer Name für «{0}»:", folder.Name),
            folder.Folder.Name, T("Umbenennen"), n => FolderNames.Problem(n, forbidden, siblings));
        if (name is null)
        {
            return;
        }

        try
        {
            await Task.Run(() => mail.RenameFolderAsync(folder.Account.Connection, folder.Folder, name));
            StatusMessage?.Invoke(this, F("Ordner in «{0}» umbenannt.", name));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Report(F("Ordner «{0}» umbenennen fehlgeschlagen", folder.Name), ex);
        }
    }

    /// <summary>"Löschen …": its mail goes to the trash, after a question that says how many there are.</summary>
    [RelayCommand]
    private async Task DeleteFolderAsync(MailFolderNode? folder)
    {
        if (folder is not { CanManage: true })
        {
            return;
        }

        if (folder.Children.Count > 0)
        {
            await Views.ChoiceDialog.ShowInFrontAsync(F("«{0}» löschen", folder.Name),
                F("«{0}» hat Unterordner. Bitte zuerst die Unterordner löschen oder verschieben.", folder.Name), (T("OK"), true, true));
            return;
        }

        int count;
        try
        {
            count = await Task.Run(() => mail.CountFolderMessagesAsync(folder.Account.Connection, folder.Folder));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Report(F("Ordner «{0}» löschen fehlgeschlagen", folder.Name), ex);
            return;
        }

        var question = count == 0 ? F("Den leeren Ordner «{0}» löschen?", folder.Name)
            : count == 1 ? F("1 E-Mail befindet sich in «{0}». Sie wird in den Papierkorb verschoben, dann wird der Ordner gelöscht.", folder.Name)
            : F("{0} E-Mails befinden sich in «{1}». Sie werden in den Papierkorb verschoben, dann wird der Ordner gelöscht.", count, folder.Name);
        if (!await Views.ChoiceDialog.ShowInFrontAsync(F("«{0}» löschen", folder.Name), question, (T("Ordner löschen"), true, false), (T("Abbrechen"), false, true)))
        {
            return;
        }

        try
        {
            // The folder list is loaded again afterwards; was this folder open, the inbox opens.
            await Task.Run(() => mail.DeleteFolderAsync(folder.Account.Connection, folder.Folder));
            StatusMessage?.Invoke(this, count == 0 ? F("Ordner «{0}» gelöscht.", folder.Name) : F("Ordner «{0}» gelöscht, {1} E-Mails im Papierkorb.", folder.Name, count));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Report(F("Ordner «{0}» löschen fehlgeschlagen", folder.Name), ex);
        }
    }

    /// <summary>"Leeren" (trash, junk): everything deleted for good, after a question.</summary>
    [RelayCommand]
    private async Task EmptyFolderAsync(MailFolderNode folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        var sure = await Views.ChoiceDialog.ShowInFrontAsync(F("«{0}» leeren", folder.Name),
            F("Alle Nachrichten in «{0}» endgültig löschen – auch die, die Neruna noch nicht geladen hat? Das lässt sich nicht rückgängig machen.", folder.Name),
            (T("Leeren"), true, false), (T("Abbrechen"), false, true));
        if (!sure)
        {
            return;
        }

        try
        {
            await Task.Run(() => mail.EmptyFolderAsync(folder.Account.Connection, folder.Folder));
            folder.UnreadCount = 0;
            if (CurrentFolder == folder)
            {
                await LoadFolderAsync(folder, null);
            }

            StatusMessage?.Invoke(this, F("«{0}» geleert.", folder.Name));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Report(F("«{0}» leeren fehlgeschlagen", folder.Name), ex);
        }
    }

    partial void OnSearchTextChanged(string value)
    {
        RebuildEntries();
        OnPropertyChanged(nameof(ShowServerSearchHint));
        _ = Search.TypedAsync(value);
    }

    partial void OnCurrentFolderChanged(MailFolderNode? value) => OnPropertyChanged(nameof(ListTitle));

    [RelayCommand]
    private async Task NewMailAsync() => await StartComposeAsync(ComposeDraft.Empty, ComposeKind.New);

    /// <summary>A saved mail (.eml) from the file system, shown like one opened from Explorer (Ctrl+O).</summary>
    [RelayCommand]
    private async Task OpenMailFileAsync()
    {
        if (await files.PickFileAsync(T("E-Mail-Datei öffnen"), T("E-Mail (.eml)"), ["*.eml"]) is { } path)
        {
            await OpenFileAsync(path);
        }
    }

    // Replies to encrypted mail are encrypted again by default.
    [RelayCommand(CanExecute = nameof(CanRespond))]
    private async Task ReplyAsync() => await RespondAsync(MessageComposer.Reply(ReadingPane!.Message!, OwnAddresses(CurrentAccount!.Account), replyAll: false), ComposeKind.Reply);

    [RelayCommand(CanExecute = nameof(CanRespond))]
    private async Task ReplyAllAsync() => await RespondAsync(MessageComposer.Reply(ReadingPane!.Message!, OwnAddresses(CurrentAccount!.Account), replyAll: true), ComposeKind.Reply);

    // Several selected: they go along as attachments – there is no single message to quote.
    [RelayCommand(CanExecute = nameof(CanRespond))]
    private async Task ForwardAsync()
    {
        if (ActionTargets.Count > 1)
        {
            await ForwardAsAttachmentAsync();
            return;
        }

        await RespondAsync(MessageComposer.Forward(ReadingPane!.Message!), ComposeKind.Forward);
    }

    /// <summary>
    /// "Speichern unter …": the selected mail as EML or PDF (the format of last time offered first); several selected go
    /// into a folder, each under its subject.
    /// </summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task SaveAsEmlAsync()
    {
        var targets = ActionTargets.ToList();
        try
        {
            var messages = new List<MimeKit.MimeMessage>();
            foreach (var message in targets)
            {
                if (FolderOf(message) is { } folder)
                {
                    messages.Add(await mail.GetMessageAsync(folder.Account.Connection, folder.Folder, message.Summary.RemoteId));
                }
            }

            if (messages.Count == 1)
            {
                if (await MailExport.SaveAsync(messages[0], files) is { } done)
                {
                    StatusMessage?.Invoke(this, done);
                }
            }
            else if (messages.Count > 1 && await files.PickFolderAsync(F("{0} E-Mails speichern in …", messages.Count)) is { } target)
            {
                StatusMessage?.Invoke(this, F("{0} E-Mails gespeichert.", await MailExport.SaveAllAsync(messages, target)));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Report(T("E-Mail konnte nicht gespeichert werden"), ex);
        }
    }

    /// <summary>Drucken (Ctrl+P): the open mail – or the selected one – as PDF in the system's viewer, which prints it.</summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task PrintAsync()
    {
        try
        {
            var message = ReadingPane?.Message;
            if (message is null && SelectedMessage is { } item && FolderOf(item) is { } folder)
            {
                message = await mail.GetMessageAsync(folder.Account.Connection, folder.Folder, item.Summary.RemoteId);
            }

            if (message is not null)
            {
                StatusMessage?.Invoke(this, T("Druckansicht wird erstellt …"));
                await MailExport.PrintAsync(message, files);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Report(T("Drucken nicht möglich"), ex);
        }
    }

    /// <summary>The selected messages (or the open one) as .eml attachments of a new mail; each is marked forwarded once sent.</summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task ForwardAsAttachmentAsync()
    {
        var targets = ActionTargets.ToList();
        var originals = new List<MimeKit.MimeMessage>();
        var forwarded = new List<(MessageItemViewModel Message, MailFolderNode Folder)>();
        try
        {
            foreach (var message in targets)
            {
                if (FolderOf(message) is not { } folder)
                {
                    continue;
                }

                originals.Add(await mail.GetMessageAsync(folder.Account.Connection, folder.Folder, message.Summary.RemoteId));
                forwarded.Add((message, folder));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Report(T("Nachrichten konnten nicht geladen werden"), ex);
            return;
        }

        if (originals.Count == 0)
        {
            return;
        }

        await StartComposeAsync(MessageComposer.ForwardAsAttachments(originals), ComposeKind.Forward, afterSent: async () =>
        {
            foreach (var (message, folder) in forwarded.Where(f => !f.Folder.Account.IsReadOnly))
            {
                await MarkRespondedAsync(message, folder, ComposeKind.Forward);
            }
        });
    }

    private async Task<ComposeViewModel?> RespondAsync(ComposeDraft draft, ComposeKind kind)
    {
        var message = SelectedMessage;
        var folder = message is null ? null : FolderOf(message);
        var compose = await StartComposeAsync(draft, kind, _opened?.Security.WasEncrypted == true,
            message is null || folder is null ? null : () => MarkRespondedAsync(message, folder, kind));

        // Replying or forwarding always means the message was read (except when the user wants to mark manually).
        if (message is { IsUnread: true } && await GetMarkAsReadModeAsync() != MarkAsReadMode.Never)
        {
            await SetReadAsync(message, read: true);
        }

        return compose;
    }

    private async Task<MarkAsReadMode> GetMarkAsReadModeAsync() =>
        Enum.TryParse<MarkAsReadMode>(await settings.GetAsync(SettingKeys.MarkAsRead), out var mode) ? mode : MarkAsReadMode.OnSelect;

    /// <summary>A new mail prefilled from outside (a mailto: link from the system).</summary>
    public Task ComposeAsync(ComposeDraft draft) => StartComposeAsync(draft, ComposeKind.New);

    /// <summary>
    /// An .eml file opened from the system: shown in a message window. Replies go out from the current account; the
    /// file itself is not changed or deleted.
    /// </summary>
    public async Task OpenFileAsync(string path)
    {
        try
        {
            var opened = await secureMime.OpenAsync(await MimeKit.MimeMessage.LoadAsync(path));
            var message = opened.Readable;
            var summary = new MessageSummary(path, message.MessageId, message.InReplyTo, message.Subject ?? string.Empty, null, [],
                message.Date == DateTimeOffset.MinValue ? File.GetLastWriteTime(path) : message.Date, MessageFlags.Seen, new FileInfo(path).Length, false, null);

            Task RespondAsync(Func<Account, ComposeDraft> draft, ComposeKind kind) =>
                CurrentAccount is { } account ? StartComposeAsync(draft(account.Account), kind) : Task.CompletedTask;

            var window = new MessageWindowViewModel(
                summary.Subject,
                preferences,
                _ => RespondAsync(a => MessageComposer.Reply(message, OwnAddresses(a), replyAll: false), ComposeKind.Reply),
                _ => RespondAsync(a => MessageComposer.Reply(message, OwnAddresses(a), replyAll: true), ComposeKind.Reply),
                _ => RespondAsync(_ => MessageComposer.Forward(message), ComposeKind.Forward),
                _ => Task.FromResult(false))
            {
                CanDelete = false,
            };
            void Show(MessageView view) =>
                window.Pane = OfferContact(ReadingPaneViewModel.ForMessage(summary, opened, view, files, _imageClient, Show, privacy.TrustAsync, privacy.HideSpamNoteAsync));
            Show(await ViewForAsync(summary, opened, loadedBefore: false));
            windows.ShowMessage(window);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Report(T("Nachricht konnte nicht geöffnet werden"), ex);
        }
    }

    /// <summary>
    /// A mail another program hands over ("Per E-Mail senden" through Simple MAPI): opened as a new mail with its
    /// recipients, subject, text and attachments – sent only when the user sends it.
    /// </summary>
    public async Task ComposeFromProgramAsync(string path)
    {
        ComposeDraft draft;
        try
        {
            draft = await MapiRequest.ReadAsync(path);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        {
            Report(T("Die Mail des anderen Programms konnte nicht übernommen werden"), ex);
            return;
        }

        // Always its own window: a program may hand over several mails at once (one per document), and the reading
        // pane holds only one – each would push the one before out.
        await StartComposeAsync(draft, ComposeKind.New, inWindow: true);
    }

    /// <summary>Starts a new mail to the given address, e.g. from a mailto: link in a message.</summary>
    public Task ComposeToAsync(string address) => StartComposeAsync(ComposeDraft.Empty with { To = address }, ComposeKind.New);

    /// <summary>A new mail to a poll's invitees with its link (Kalender → Terminumfragen → Mail an die Eingeladenen).</summary>
    public Task ComposePollAsync(Neruna.Contracts.Cloud.CloudPoll poll, string? password)
    {
        ArgumentNullException.ThrowIfNull(poll);
        var to = string.Join(", ", poll.Participants.Where(p => p.Invited && !string.IsNullOrWhiteSpace(p.Email))
            .Select(p => string.IsNullOrWhiteSpace(p.Name) ? p.Email! : new MimeKit.MailboxAddress(p.Name, p.Email!).ToString()));
        // Above the signature (as a quick action's text), not below it like a quoted mail.
        var (html, _) = Neruna.Core.Cloud.SchedulingPolls.InvitationText(poll, password);
        return StartComposeAsync(ComposeDraft.Empty with { To = to, Subject = F("Terminumfrage: {0}", poll.Title), LeadHtml = html }, ComposeKind.New);
    }

    private bool CanRespond() => ReadingPane?.Message is not null && CurrentAccount is not null;

    private IReadOnlyList<MessageItemViewModel> _selectedMessages = [];

    /// <summary>Messages selected in the list (Ctrl/Shift-click), set by the view. Actions apply to all of them.</summary>
    public IReadOnlyList<MessageItemViewModel> SelectedMessages
    {
        get => _selectedMessages;
        set
        {
            _selectedMessages = value;
            OnPropertyChanged(nameof(SelectionText));
        }
    }

    /// <summary>"3 ausgewählt" above the list when more than one message is selected.</summary>
    public string? SelectionText => SelectedMessages.Count > 1 ? F("{0} ausgewählt", SelectedMessages.Count) : null;

    // What actions work on: every selected message, at least the open one.
    private IReadOnlyList<MessageItemViewModel> ActionTargets =>
        SelectedMessages.Count > 0 ? SelectedMessages : SelectedMessage is { } message ? [message] : [];

    // Concurrent: Delete pressed again while the server still works on the one before must delete the next mail, not
    // be swallowed (a command that is still running would refuse). The list changes at once; the server work queues up
    // in RunOnMessagesAsync. The same for archiving, flagging and marking as read.
    [RelayCommand(CanExecute = nameof(HasSelection), AllowConcurrentExecutions = true)]
    private async Task DeleteAsync()
    {
        var targets = ActionTargets;
        if (!InReadOnly(targets) && await ConfirmPermanentAsync(targets))
        {
            await RunOnMessagesAsync(targets, T("Löschen"), (connection, folder, ids) => mail.DeleteAsync(connection, folder, ids), removesMessages: true, movesTo: TrashOf);
        }
    }

    /// <summary>
    /// Into the trash: no question (Ctrl+Z brings it back). Inside the trash, or in an account without one, mail is gone
    /// for good: asked every time.
    /// </summary>
    private async Task<bool> ConfirmPermanentAsync(IReadOnlyList<MessageItemViewModel> messages)
    {
        var gone = messages.Count(m => FolderOf(m) is { } folder && TrashOf(folder) is null);
        return gone == 0 || await AskPermanentAsync(gone);
    }

    private static Task<bool> AskPermanentAsync(int gone) =>
        Infrastructure.DeleteConfirmation.AskAlwaysAsync(T("Endgültig löschen"),
            gone == 1 ? T("Die Nachricht wird endgültig gelöscht. Das lässt sich nicht rückgängig machen.")
                : F("{0} Nachrichten werden endgültig gelöscht. Das lässt sich nicht rückgängig machen.", gone),
            T("Endgültig löschen"));

    [RelayCommand(CanExecute = nameof(HasSelection), AllowConcurrentExecutions = true)]
    private async Task ArchiveAsync()
    {
        if (!InReadOnly(ActionTargets))
        {
            await RunOnMessagesAsync(ActionTargets, T("Archivieren"), (connection, folder, ids) => mail.ArchiveAsync(connection, folder, ids), removesMessages: true,
                movesTo: f => f.Account.AllFolders().FirstOrDefault(n => n.Folder.Role == FolderRole.Archive));
        }
    }

    // Outlook data files are only read: says so instead of failing.
    private bool InReadOnly(IReadOnlyList<MessageItemViewModel> messages)
    {
        if (!messages.Any(m => FolderOf(m)?.Account.IsReadOnly == true))
        {
            return false;
        }

        StatusMessage?.Invoke(this, T("Outlook-Datendateien werden nur gelesen – Nachrichten lassen sich in ein anderes Konto kopieren (ziehen)."));
        return true;
    }

    [RelayCommand(CanExecute = nameof(HasSelection), AllowConcurrentExecutions = true)]
    private async Task ToggleFlagAsync()
    {
        // The first selected message decides whether all get flagged or unflagged.
        var targets = ActionTargets;
        var flag = !targets[0].IsFlagged;
        await RunOnMessagesAsync(targets, T("Kennzeichnen"), async (connection, folder, ids) =>
        {
            await mail.SetFlagsAsync(connection, folder, ids, MessageFlags.Flagged, flag);
            foreach (var message in targets)
            {
                message.IsFlagged = flag;
            }
        }, removesMessages: false);
    }

    [RelayCommand(CanExecute = nameof(HasSelection), AllowConcurrentExecutions = true)]
    private Task ToggleReadAsync()
    {
        var targets = ActionTargets;
        return SetReadAsync(targets, targets[0].IsUnread);
    }

    /// <summary>Right-click menu: all selected mails read, or all unread (both offered when the selection is mixed).</summary>
    [RelayCommand(CanExecute = nameof(HasSelection), AllowConcurrentExecutions = true)]
    private Task MarkReadAsync() => SetReadAsync(ActionTargets, read: true);

    [RelayCommand(CanExecute = nameof(HasSelection), AllowConcurrentExecutions = true)]
    private Task MarkUnreadAsync() => SetReadAsync(ActionTargets, read: false);

    /// <summary>Which of the two the menu offers for the selected mails.</summary>
    internal (bool AnyUnread, bool AnyRead) ReadStates()
    {
        var targets = ActionTargets;
        return (targets.Any(m => m.IsUnread), targets.Any(m => !m.IsUnread));
    }

    private Task SetReadAsync(MessageItemViewModel message, bool read) => SetReadAsync([message], read);

    private async Task SetReadAsync(IReadOnlyList<MessageItemViewModel> messages, bool read)
    {
        var changing = messages.Where(m => m.IsUnread == read).ToList();
        try
        {
            foreach (var group in changing.GroupBy(FolderOf))
            {
                if (group.Key is not { } folder)
                {
                    continue;
                }

                await mail.SetFlagsAsync(folder.Account.Connection, folder.Folder, group.Select(m => m.Summary.RemoteId).ToList(), MessageFlags.Seen, read);
                foreach (var message in group)
                {
                    message.IsUnread = !read;
                }

                folder.UnreadCount += read ? -group.Count() : group.Count();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Report(T("Gelesen-Status konnte nicht gesetzt werden"), ex);
        }
    }

    // Sent: the original gets "beantwortet" or "weitergeleitet" – on the server, so other programs see it too.
    private async Task MarkRespondedAsync(MessageItemViewModel message, MailFolderNode folder, ComposeKind kind)
    {
        var flag = kind == ComposeKind.Forward ? MessageFlags.Forwarded : MessageFlags.Answered;
        try
        {
            await mail.SetFlagsAsync(folder.Account.Connection, folder.Folder, [message.Summary.RemoteId], flag, add: true);
            if (flag == MessageFlags.Forwarded)
            {
                message.IsForwarded = true;
            }
            else
            {
                message.IsAnswered = true;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Report(flag == MessageFlags.Forwarded ? T("Markierung «weitergeleitet» konnte nicht gesetzt werden") : T("Markierung «beantwortet» konnte nicht gesetzt werden"), ex);
        }
    }

    private static string[] OwnAddresses(Account account) => [.. account.Identities.Select(i => i.Email)];

    // New mails open in their own window (more room), replies and forwards in the reading pane – both as set in
    // Einstellungen → Schreiben. Without a reading pane there is no room for it inline: always a window.
    private async Task<bool> OpensInWindowAsync(bool newMail) =>
        ListLayout.Pane == ReadingPanePosition.None
        || await settings.GetBoolAsync(newMail ? SettingKeys.ComposeNewInWindow : SettingKeys.ComposeInWindow, fallback: newMail);

    /// <returns>The compose form shown, or null when none could be opened.</returns>
    /// <param name="inWindow">Its own window whatever the setting (from a message window); null: as set.</param>
    private async Task<ComposeViewModel?> StartComposeAsync(ComposeDraft draft, ComposeKind kind, bool encrypt = false, Func<Task>? afterSent = null, bool? inWindow = null)
    {
        var chosen = draft.FromAccountId is { } fromId ? Accounts.FirstOrDefault(a => a.Account.Id == fromId) : null;
        if ((chosen ?? CurrentAccount) is not { Account.EmailAddress: not null } account)
        {
            StatusMessage?.Invoke(this, T("Kein E-Mail-Konto vorhanden."));
            return null;
        }

        try
        {
            // Without a reading pane there is no room for it inline: its own window.
            var window = inWindow ?? await OpensInWindowAsync(kind == ComposeKind.New);
            var compose = CreateCompose(account.Account, account.Connection, draft, kind, encrypt, window);
            compose.AfterSent = afterSent;
            await compose.InitializeAsync();
            await ShowComposeAsync(compose);
            return compose;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Report(T("Verfassen konnte nicht geöffnet werden"), ex);
            return null;
        }
    }

    /// <summary>Right-click on an account → "Serverregeln …": Einstellungen → Serverregeln on this account.</summary>
    public event EventHandler<Account>? ServerRulesRequested;

    [RelayCommand]
    private void OpenServerRules(MailAccountNode node) => ServerRulesRequested?.Invoke(this, node.Account);

    /// <summary>A contact was saved or changed: completion and the sender check read the address books again.</summary>
    public void ContactsChanged() => recipients.Forget();

    /// <summary>"+" beside a sender (or a recipient) that is no contact yet: the contact window opens.</summary>
    public event EventHandler<ContactFromMail>? AddContactRequested;

    /// <summary>The contact window beside the mail (not modal: the mail stays readable to copy from).</summary>
    public Task<bool> ShowContactEditorAsync(ContactEditorViewModel editor) => windows.ShowContactEditorAsync(editor);

    // The "+" beside the sender shows when the sender is in no address book and is no own address; a contact's
    // picture replaces the initials.
    /// <summary>"Kontakt anzeigen" for a recipient of the open mail: the contacts page with that contact.</summary>
    public event EventHandler<MailAddress>? ShowContactRequested;

    private ReadingPaneViewModel OfferContact(ReadingPaneViewModel pane)
    {
        // The recipients: new mail to them, their contact or a new one.
        pane.MailTo = address => _ = StartComposeAsync(ComposeDraft.Empty with
        {
            To = address.Name is { Length: > 0 } name ? $"{name} <{address.Address}>" : address.Address,
        }, ComposeKind.New);
        pane.ShowContact = address => ShowContactRequested?.Invoke(this, address);
        pane.AddContact = (address, saved) => AddContactRequested?.Invoke(this, new ContactFromMail(address, null, saved));
        pane.ConfirmPgpKeyAction = async fingerprint =>
        {
            await secureMime.ConfirmPgpKeyAsync(fingerprint);
            // Shown again (pictures, original layout) with the key confirmed.
            if (_opened is { } opened && ReferenceEquals(opened.Readable, pane.Message))
            {
                _opened = opened with { Security = opened.Security.WithPgpKeyConfirmed(fingerprint) };
            }
        };
        _ = CheckRecipientsAsync(pane);

        if (pane.Sender is { } sender)
        {
            var own = Accounts.Any(a => a.Account.Owns(sender.Address));
            if (!own)
            {
                // The sender's signature may give phone, address and more.
                pane.AddSender = saved => AddContactRequested?.Invoke(this, new ContactFromMail(sender, pane.Message, saved));
            }

            _ = CheckSenderAsync(pane, sender.Address, offerContact: !own);
        }

        return pane;
    }

    private async Task CheckSenderAsync(ReadingPaneViewModel pane, string address, bool offerContact)
    {
        try
        {
            var contact = await recipients.FindContactAsync(address);
            pane.CanAddSender = offerContact && contact is null;
            pane.IsSenderContact = contact is not null;
            if (contact?.Photo is { } photo)
            {
                pane.SenderPhoto = await Task.Run(() => ContactPhotoBitmap.From(photo, 96));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Contacts not readable for the sender check");
        }
    }

    // Each recipient: in an address book ("Kontakt anzeigen", its name when the mail has none) or not ("hinzufügen").
    private async Task CheckRecipientsAsync(ReadingPaneViewModel pane)
    {
        try
        {
            foreach (var recipient in pane.AllRecipients)
            {
                var contact = await recipients.FindContactAsync(recipient.Address);
                recipient.IsContact = contact is not null;
                recipient.CanAdd = contact is null && !Accounts.Any(a => a.Account.Owns(recipient.Address));
                if (recipient.Name is null && contact?.DisplayName is { Length: > 0 } contactName)
                {
                    recipient.Name = contactName;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Contacts not readable for the recipients");
        }
    }

    // Recipients without a contact go to "Verwendete Adressen": suggested when typing next time.
    private async Task CollectAddressesAsync(MimeMessage message)
    {
        try
        {
            var addresses = message.To.Mailboxes.Concat(message.Cc.Mailboxes).Concat(message.Bcc.Mailboxes)
                .Select(m => new MailAddress(m.Name, m.Address)).ToList();
            if (await Task.Run(() => addressCollector.CollectAsync(addresses)) > 0)
            {
                recipients.Forget();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Recipients not kept in \"Verwendete Adressen\"");
        }
    }

    private ComposeViewModel CreateCompose(Account account, ServiceConnection connection, ComposeDraft draft, ComposeKind kind, bool encrypt, bool inWindow)
    {
        var compose = new ComposeViewModel(mail, account, connection, draft, files, secureMime, settings, signatures, kind, encrypt, inWindow,
            [.. Accounts.Select(a => (a.Account, a.Connection))])
        {
            Recipients = recipients,
            Preferences = preferences,
            TextTemplates = textTemplates,
            Calendars = new ComposeCalendar(calendar, invitations, windows, meetings, categories),
            Polls = polls,
            PdfSecurity = pdfSecurity,
            AttachmentReminder = attachmentReminder,
        };
        compose.Ai = new ComposeAiViewModel(ai, compose);
        compose.Sent += (_, message) => _ = CollectAddressesAsync(message);
        compose.Closed += async (_, sent) =>
        {
            if (Compose == compose)
            {
                Compose = null;
            }

            if (sent)
            {
                StatusMessage?.Invoke(this, T("Nachricht gesendet."));
            }

            await RefreshDraftsAsync(compose.Connection.Id, folderMayBeNew: false);
        };
        compose.Notice += (_, text) => StatusMessage?.Invoke(this, text);
        compose.DraftChanged += async (_, _) => await RefreshDraftsAsync(compose.Connection.Id, folderMayBeNew: true);
        compose.PopOutRequested += async (_, _) =>
        {
            // The draft moves over as HTML (with its saved copy); the inline editor is discarded afterwards.
            // One draft only: the window goes on with the same saved copy, recipients, attachments, text and caret.
            var dirty = compose.IsDirty;
            var caret = await compose.CaretAsync();
            var (current, sign, encryptCurrent) = await compose.CaptureAsync();
            var window = CreateCompose(compose.Account, compose.Connection, current, compose.Kind, encryptCurrent, inWindow: true);
            window.AfterSent = compose.AfterSent;
            window.Formatting.SpellLanguage = compose.Formatting.SpellLanguage; // the popped-out draft keeps its spell check
            window.StartCaret = caret;
            window.ShowCc = compose.ShowCc;
            window.ShowBcc = compose.ShowBcc;
            if (dirty)
            {
                window.MarkChanged();
            }

            await window.InitializeAsync(sign, encryptCurrent);
            if (Compose == compose)
            {
                Compose = null;
            }

            await ShowComposeAsync(window);
        };
        return compose;
    }

    private async Task ShowComposeAsync(ComposeViewModel compose)
    {
        if (compose.IsWindow)
        {
            windows.ShowCompose(compose);
            return;
        }

        // Only one inline draft: the one open so far is kept in "Entwürfe".
        if (Compose is { } previous && previous != compose)
        {
            await previous.SaveOnLeaveAsync();
        }

        Compose = compose;
    }

    private async Task LeaveComposeThenOpenAsync(MessageItemViewModel message)
    {
        if (Compose is { } compose)
        {
            await compose.SaveOnLeaveAsync();
            if (Compose == compose)
            {
                Compose = null;
            }
        }

        if (SelectedEntry == message)
        {
            await OpenMessageAsync(message);
        }
    }

    /// <summary>
    /// Opens a message in its own window (double-click). It is loaded independently of the reading pane, so the window
    /// stays when the user moves on in the list or to another folder.
    /// </summary>
    public async Task OpenInWindowAsync(MessageItemViewModel message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (FolderOf(message) is not { } folder)
        {
            return;
        }

        try
        {
            var opened = await secureMime.OpenAsync(await mail.GetMessageAsync(folder.Account.Connection, folder.Folder, message.Summary.RemoteId));
            var account = folder.Account;

            Task RespondAsync(ComposeDraft draft, ComposeKind kind) =>
                StartComposeInWindowAsync(account, draft, kind, opened.Security.WasEncrypted, message, folder);

            var window = new MessageWindowViewModel(
                message.Summary.Subject,
                preferences,
                _ => RespondAsync(MessageComposer.Reply(opened.Readable, OwnAddresses(account.Account), replyAll: false), ComposeKind.Reply),
                _ => RespondAsync(MessageComposer.Reply(opened.Readable, OwnAddresses(account.Account), replyAll: true), ComposeKind.Reply),
                _ => RespondAsync(MessageComposer.Forward(opened.Readable), ComposeKind.Forward),
                _ => DeleteFromWindowAsync(message, folder));
            async Task ShowAsync(MessageView view)
            {
                var shown = view;
                var pane = window.Pane = OfferContact(ReadingPaneViewModel.ForMessage(message.Summary, opened, view, files, _imageClient, next =>
                {
                    if (next.AllowRemoteContent && !shown.AllowRemoteContent)
                    {
                        _ = RememberRemoteContentAsync(message.Summary);
                    }

                    _ = ShowAsync(next);
                }, privacy.TrustAsync, privacy.HideSpamNoteAsync));
                // The quick actions and the PDF stamps work here, for this mail (replies in their own window too).
                var context = new QuickActionContext(pane, message, folder, InWindow: true, opened.Security.WasEncrypted, () => window.Pane == pane);
                pane.AttachmentActions = AttachmentActionsFor(context);
                _ = OfferAttachmentRemovalAsync(pane, message, folder, opened, async changed =>
                {
                    // The window goes on with the new version: answers and "Löschen" mean that one.
                    message = changed;
                    opened = await secureMime.OpenAsync(await mail.GetMessageAsync(folder.Account.Connection, folder.Folder, changed.Summary.RemoteId));
                    await ShowAsync(await ViewForAsync(changed.Summary, opened, shown.AllowRemoteContent));
                });
                window.QuickActions = pane.QuickActions = await QuickActionsForWindowAsync(context);
            }

            await ShowAsync(await ViewForAsync(message.Summary, opened, await IsRemoteContentAllowedAsync(message.Summary)));
            windows.ShowMessage(window);

            if (message.IsUnread && await GetMarkAsReadModeAsync() != MarkAsReadMode.Never)
            {
                await SetReadAsync(message, read: true);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Report(T("Nachricht konnte nicht geöffnet werden"), ex);
        }
    }

    // From a message window, replies always get their own window as well.
    private async Task StartComposeInWindowAsync(MailAccountNode account, ComposeDraft draft, ComposeKind kind, bool encrypt, MessageItemViewModel message, MailFolderNode folder)
    {
        try
        {
            var compose = CreateCompose(account.Account, account.Connection, draft, kind, encrypt, inWindow: true);
            compose.AfterSent = () => MarkRespondedAsync(message, folder, kind);
            await compose.InitializeAsync();
            await ShowComposeAsync(compose);
            if (message.IsUnread && CurrentFolder == folder && await GetMarkAsReadModeAsync() != MarkAsReadMode.Never)
            {
                await SetReadAsync(message, read: true);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Report(T("Antworten fehlgeschlagen"), ex);
        }
    }

    private async Task<bool> DeleteFromWindowAsync(MessageItemViewModel message, MailFolderNode folder)
    {
        if (TrashOf(folder) is null && !await AskPermanentAsync(1))
        {
            return false;
        }

        // Still in the list: delete like from the toolbar (the list and counters follow).
        if (_allMessages.Contains(message))
        {
            return await RunOnMessagesAsync([message], T("Löschen"), (connection, f, ids) => mail.DeleteAsync(connection, f, ids), removesMessages: true, movesTo: TrashOf);
        }

        try
        {
            await mail.DeleteAsync(folder.Account.Connection, folder.Folder, [message.Summary.RemoteId]);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Report(T("Löschen fehlgeschlagen"), ex);
            return false;
        }
    }

    /// <summary>Continues a saved draft ("Entwürfe": "Bearbeiten" or double-click).</summary>
    [RelayCommand(CanExecute = nameof(CanEditDraft))]
    private async Task EditDraftAsync()
    {
        if (SelectedMessage is not { } message || FolderOf(message) is not { } folder)
        {
            return;
        }

        try
        {
            var mime = await mail.GetMessageAsync(folder.Account.Connection, folder.Folder, message.Summary.RemoteId);
            var draft = MessageComposer.FromDraft(mime, message.Summary.RemoteId);
            if (Compose is { IsFinished: false } open && open.MessageId == draft.MessageId)
            {
                return;
            }

            var inWindow = await OpensInWindowAsync(newMail: draft.InReplyTo is null);
            var compose = CreateCompose(folder.Account.Account, folder.Account.Connection, draft, ComposeKind.New, encrypt: false, inWindow);
            await compose.InitializeAsync();
            await ShowComposeAsync(compose);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Report(T("Entwurf konnte nicht geöffnet werden"), ex);
        }
    }

    private bool CanEditDraft() => IsDraftsFolder && HasSelection;

    /// <summary>
    /// "Als Entwurf öffnen" on a sent mail: the same recipients, subject, text and attachments in a new draft – to send it
    /// once more, to someone else or with something added. The sent mail stays as it is.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanOpenAsDraft))]
    private async Task OpenAsDraftAsync()
    {
        if (SelectedMessage is not { } message || FolderOf(message) is not { } folder)
        {
            return;
        }

        try
        {
            var opened = await secureMime.OpenAsync(await mail.GetMessageAsync(folder.Account.Connection, folder.Folder, message.Summary.RemoteId));
            // A new draft: no draft id (nothing to replace) and a new Message-ID when it is sent.
            var draft = MessageComposer.FromDraft(opened.Readable, string.Empty) with { DraftRemoteId = null, MessageId = null };
            var inWindow = await OpensInWindowAsync(newMail: true);
            var compose = CreateCompose(folder.Account.Account, folder.Account.Connection, draft, ComposeKind.New, opened.Security.WasEncrypted, inWindow);
            await compose.InitializeAsync();
            await ShowComposeAsync(compose);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Report(T("Nachricht konnte nicht als Entwurf geöffnet werden"), ex);
        }
    }

    private bool CanOpenAsDraft() => IsSentFolder && HasSelection;

    // The open "Entwürfe" list follows saves, and a folder just created for the first draft appears in the tree –
    // but not while a draft is open inline (reloading would close it).
    private async Task RefreshDraftsAsync(Guid connectionId, bool folderMayBeNew)
    {
        // The number after "Entwürfe": a saved (or sent, discarded) draft shows at once, also while one is open.
        if (Accounts.SelectMany(a => a.AllFolders()).FirstOrDefault(f => f.Folder.ConnectionId == connectionId && f.Folder.Role == FolderRole.Drafts) is { } drafts
            && (await mail.GetFoldersAsync(connectionId)).FirstOrDefault(f => f.RemoteId == drafts.Folder.RemoteId) is { } stored)
        {
            drafts.TotalCount = stored.TotalCount;
        }

        if (Compose is not null)
        {
            return;
        }

        if (folderMayBeNew && !Accounts.SelectMany(a => a.AllFolders()).Any(f => f.Folder.ConnectionId == connectionId && f.Folder.Role == FolderRole.Drafts))
        {
            await ReloadAsync();
        }
        else if (IsDraftsFolder && CurrentFolder is { } folder && folder.Folder.ConnectionId == connectionId)
        {
            await LoadFolderAsync(folder, SelectedMessage?.Summary.RemoteId);
        }
    }

    /// <summary>Drag &amp; drop target check: any other folder, also of another account.</summary>
    public bool CanMoveTo(MailFolderNode target) => !target.Account.IsReadOnly && (IsSearchMode || (CurrentFolder is { } folder && target != folder));

    /// <summary>
    /// Moves messages (dragged from the list) into <paramref name="target"/>. Within an account the server moves them
    /// (IMAP MOVE); into another account each message is copied there and only then removed here.
    /// </summary>
    /// <summary>
    /// The third mail of a sender moved by hand into the same folder: Neruna offers a quick action for it (the main
    /// window asks; Einstellungen → Schnellaktionen can turn it off).
    /// </summary>
    public event EventHandler<QuickActionSuggestion>? QuickActionSuggested;

    /// <summary>
    /// The folder dialog over all accounts, opened and closed as last time (kept in the settings).
    /// </summary>
    /// <returns>The folder chosen, or null when cancelled.</returns>
    internal async Task<MailFolderNode?> ChooseFolderAsync(string title, MailFolderNode? current)
    {
        var expanded = await settings.GetListAsync(SettingKeys.FolderPickerExpanded);
        var picker = new FolderPickerViewModel(Accounts, current, title, expanded);
        var chosen = await windows.ShowFolderPickerAsync(picker);
        await settings.SetListAsync(SettingKeys.FolderPickerExpanded, picker.ExpandedKeys);
        return chosen;
    }

    /// <summary>Right click → "Verschieben nach …": the selected messages into a folder of any account.</summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task MoveToChosenFolderAsync()
    {
        var messages = ActionTargets.ToList();
        if (messages.Count > 0 && await ChooseFolderAsync(T("In welchen Ordner verschieben?"), FolderOf(messages[0])) is { } target)
        {
            await MoveToFolderAsync(messages, target);
        }
    }

    /// <summary>Right click → "Kopieren nach …": a copy of the selected messages in a folder of any account.</summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task CopyToChosenFolderAsync()
    {
        var messages = ActionTargets.ToList();
        if (messages.Count > 0 && await ChooseFolderAsync(T("In welchen Ordner kopieren?"), FolderOf(messages[0])) is { } target)
        {
            await CopyToFolderAsync(messages, target);
        }
    }

    /// <summary>A copy in <paramref name="target"/>, in this or another account; the messages stay where they are.</summary>
    public async Task CopyToFolderAsync(IReadOnlyList<MessageItemViewModel> messages, MailFolderNode target)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(target);
        messages = messages.Where(m => FolderOf(m) is { } from && from != target).ToList();
        if (target.Account.IsReadOnly || messages.Count == 0)
        {
            return;
        }

        var unread = messages.Count(m => m.IsUnread);
        var what = messages.Count == 1 ? T("Nachricht") : F("{0} Nachrichten", messages.Count);
        if (await RunOnMessagesAsync(messages, T("Kopieren"), (connection, folder, ids) => mail.CopyAsync(connection, folder,
                messages.Where(m => ids.Contains(m.Summary.RemoteId) && FolderOf(m)!.Folder == folder).Select(m => m.Summary).ToList(), target.Account.Connection, target.Folder),
            removesMessages: false))
        {
            target.UnreadCount += unread;
            StatusMessage?.Invoke(this, F("{0} nach «{1}» ({2}) kopiert.", what, target.Name, target.Account.Title));
        }
    }

    /// <param name="byQuickAction">Moved by a quick action: not counted for suggesting one.</param>
    public async Task MoveToFolderAsync(IReadOnlyList<MessageItemViewModel> messages, MailFolderNode target, bool byQuickAction = false)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(target);
        // Messages already in the target stay where they are (a search may mix folders).
        messages = messages.Where(m => FolderOf(m) is { } from && from != target).ToList();
        if (!CanMoveTo(target) || messages.Count == 0)
        {
            return;
        }

        var sameAccount = messages.All(m => FolderOf(m)!.Account.Connection.Id == target.Account.Connection.Id);
        var unread = messages.Count(m => m.IsUnread);
        var what = messages.Count == 1 ? T("Nachricht") : F("{0} Nachrichten", messages.Count);

        // Out of an Outlook data file: copied, the file stays as it is.
        var copies = messages.All(m => FolderOf(m)!.Account.IsReadOnly);
        if (sameAccount && copies)
        {
            InReadOnly(messages);
            return;
        }

        if (copies)
        {
            StatusMessage?.Invoke(this, F("{0} werden ins Konto {1} kopiert …", what, target.Account.Title));
            if (await RunOnMessagesAsync(messages, T("Kopieren"), (connection, folder, ids) => mail.MoveToAccountAsync(connection, folder,
                    messages.Where(m => ids.Contains(m.Summary.RemoteId) && FolderOf(m)!.Folder == folder).Select(m => m.Summary).ToList(), target.Account.Connection, target.Folder),
                removesMessages: false))
            {
                target.UnreadCount += unread;
                StatusMessage?.Invoke(this, F("{0} nach «{1}» ({2}) kopiert.", what, target.Name, target.Account.Title));
            }

            return;
        }

        if (InReadOnly(messages))
        {
            return;
        }

        if (!sameAccount)
        {
            StatusMessage?.Invoke(this, F("{0} werden ins Konto {1} verschoben …", what, target.Account.Title));
        }

        Func<ServiceConnection, MailFolder, IReadOnlyCollection<string>, Task> operation = sameAccount
            ? (connection, folder, ids) => mail.MoveAsync(connection, folder, ids, target.Folder)
            : (connection, folder, ids) => connection.Id == target.Account.Connection.Id
                ? mail.MoveAsync(connection, folder, ids, target.Folder)
                : mail.MoveToAccountAsync(connection, folder, messages.Where(m => ids.Contains(m.Summary.RemoteId) && FolderOf(m)!.Folder == folder).Select(m => m.Summary).ToList(), target.Account.Connection, target.Folder);

        if (await RunOnMessagesAsync(messages, T("Verschieben"), operation, removesMessages: true, movesTo: _ => target))
        {
            target.UnreadCount += unread;
            StatusMessage?.Invoke(this, sameAccount
                ? F("{0} nach «{1}» verschoben.", what, target.Name)
                : F("{0} nach «{1}» ({2}) verschoben.", what, target.Name, target.Account.Title));
            if (sameAccount && !byQuickAction)
            {
                await SuggestQuickActionAsync(messages, target);
            }
        }
    }

    private async Task SuggestQuickActionAsync(IReadOnlyList<MessageItemViewModel> messages, MailFolderNode target)
    {
        try
        {
            foreach (var message in messages)
            {
                if (await suggestions.RecordMoveAsync(target.Account.Account.Id, message.Summary.From?.Address, message.Summary.From?.Name, target.Folder) is { } suggestion)
                {
                    QuickActionSuggested?.Invoke(this, suggestion);
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Quick action suggestion failed");
        }
    }

    /// <returns>True if the operation succeeded.</returns>
    // Moved or deleted messages leave the list at once; the server work follows one operation at a time (each opens a
    // connection, moves, then syncs the target – a second or two). Until it is done, a refresh must not bring them back.
    private readonly SemaphoreSlim _serverOperations = new(1, 1);
    private readonly HashSet<string> _leaving = new(StringComparer.Ordinal);

    private static string LeavingKey(MailFolder folder, string remoteId) => $"{FolderKey(folder)}|{remoteId}";

    // Deleting moves into the account's trash – except inside it (then it is gone for good, nothing to undo).
    private static MailFolderNode? TrashOf(MailFolderNode folder) => folder.Folder.Role == FolderRole.Trash
        ? null
        : folder.Account.AllFolders().FirstOrDefault(n => n.Folder.Role == FolderRole.Trash);

    // Ctrl+Z: the last move, archiving or deleting into the trash – per source folder, where they went and what they were.
    private sealed record UndoStep(MailFolderNode From, MailFolderNode To, IReadOnlyList<MessageSummary> Messages);

    private IReadOnlyList<UndoStep>? _undo;

    /// <summary>
    /// Runs <paramref name="operation"/> per folder. <paramref name="movesTo"/> names where the messages of a folder end
    /// up when the operation moves them; then Ctrl+Z can bring them back (any other operation forgets the last one).
    /// </summary>
    private async Task<bool> RunOnMessagesAsync(IReadOnlyList<MessageItemViewModel> messages, string action, Func<ServiceConnection, MailFolder, IReadOnlyCollection<string>, Task> operation, bool removesMessages,
        Func<MailFolderNode, MailFolderNode?>? movesTo = null)
    {
        if (messages.Count == 0 || messages.Any(m => FolderOf(m) is null))
        {
            return false;
        }

        var groups = messages.GroupBy(m => FolderOf(m)!).ToList();
        var undo = movesTo is null
            ? []
            : groups.Select(g => movesTo(g.Key) is { } to && to != g.Key ? new UndoStep(g.Key, to, [.. g.Select(m => m.Summary)]) : null).OfType<UndoStep>().ToList();
        if (removesMessages)
        {
            _undo = null;
        }

        var leaving = removesMessages ? groups.SelectMany(g => g.Select(m => LeavingKey(g.Key.Folder, m.Summary.RemoteId))).ToList() : [];
        if (removesMessages)
        {
            _leaving.UnionWith(leaving);
            foreach (var group in groups)
            {
                group.Key.UnreadCount -= group.Count(m => m.IsUnread);
            }

            var index = messages.Select(m => Entries.IndexOf(m)).Where(i => i >= 0).DefaultIfEmpty(0).Min();
            var wasSelected = SelectedMessage is { } open && messages.Contains(open);
            var removed = messages.ToHashSet();
            _allMessages = _allMessages.Where(m => !removed.Contains(m)).ToList();
            SelectedMessages = [];
            RebuildEntries();

            // Continue with the next message (only if the open one was removed).
            if (wasSelected)
            {
                ReadingPane = null;
                SelectedEntry = Entries.Skip(Math.Max(0, index)).OfType<MessageItemViewModel>().FirstOrDefault()
                                ?? Entries.OfType<MessageItemViewModel>().LastOrDefault();
            }
        }

        await _serverOperations.WaitAsync();
        try
        {
            foreach (var group in groups)
            {
                await operation(group.Key.Account.Connection, group.Key.Folder, group.Select(m => m.Summary.RemoteId).ToList());
            }

            _undo = undo.Count > 0 ? undo : null;
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Report($"{action} fehlgeschlagen", ex);
            if (removesMessages)
            {
                // Part of a multi-message move may have succeeded: show what is really there now.
                _leaving.ExceptWith(leaving);
                await Tree.UpdateCountsAsync();
                if (!IsSearchMode && CurrentFolder is { } folder)
                {
                    await LoadFolderAsync(folder, SelectedMessage?.Summary.RemoteId);
                }
            }

            return false;
        }
        finally
        {
            _leaving.ExceptWith(leaving);
            _serverOperations.Release();
        }
    }

    /// <summary>Ctrl+Z in the mail list: moves the messages of the last move, archiving or deleting back.</summary>
    [RelayCommand]
    private async Task UndoAsync()
    {
        if (_undo is not { } undo)
        {
            StatusMessage?.Invoke(this, T("Nichts zum Rückgängigmachen."));
            return;
        }

        _undo = null;
        var back = 0;
        await _serverOperations.WaitAsync();
        try
        {
            foreach (var step in undo)
            {
                back += await mail.MoveBackAsync(step.To.Account.Connection, step.To.Folder, step.Messages, step.From.Account.Connection, step.From.Folder);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Report(T("Rückgängigmachen fehlgeschlagen"), ex);
        }
        finally
        {
            _serverOperations.Release();
        }

        await Tree.UpdateCountsAsync();
        if (!IsSearchMode && CurrentFolder is { } folder)
        {
            await LoadFolderAsync(folder, SelectedMessage?.Summary.RemoteId);
        }

        var what = back == 1 ? T("Nachricht") : F("{0} Nachrichten", back);
        StatusMessage?.Invoke(this, back == 0
            ? T("Rückgängig nicht möglich: Die Nachrichten sind dort nicht mehr zu finden.")
            : F("Rückgängig: {0} zurück nach «{1}».", what, undo[0].From.Name));
    }

    private async Task OpenFolderAsync(MailFolderNode folder, string? messageToSelect = null)
    {
        await LoadFolderAsync(folder, messageToSelect);

        // Opening a folder refreshes it from the server in the background.
        try
        {
            await Task.Run(() => mail.SyncFolderAsync(folder.Account.Connection, folder.Folder));
            if (CurrentFolder == folder)
            {
                var updated = (await mail.GetFoldersAsync(folder.Folder.ConnectionId)).FirstOrDefault(f => f.RemoteId == folder.Folder.RemoteId);
                folder.UnreadCount = updated?.UnreadCount ?? folder.UnreadCount;
                folder.TotalCount = updated?.TotalCount ?? folder.TotalCount;
                await RefreshCurrentFolderAsync();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Folder sync failed for {Folder}", folder.Folder.RemoteId);
        }
    }

    /// <summary>
    /// After a sync (periodic or push): updates unread counts and the open list in place. Messages already shown keep
    /// their entry, so the selection, the reading pane and a draft being written stay as they are. Rebuilds the tree
    /// only when accounts or folders changed.
    /// </summary>
    public async Task RefreshAfterSyncAsync()
    {
        if (!await Tree.UpdateCountsAsync())
        {
            await ReloadAsync();
            return;
        }

        await RefreshCurrentFolderAsync();
    }

    /// <summary>A push sync of one folder: counts of that folder, and the list if it is open.</summary>
    public async Task RefreshFolderAsync(Guid connectionId, string folderRemoteId)
    {
        var node = Accounts.SelectMany(a => a.AllFolders()).FirstOrDefault(f => f.Folder.ConnectionId == connectionId && f.Folder.RemoteId == folderRemoteId);
        if (node is null)
        {
            return;
        }

        var updated = (await mail.GetFoldersAsync(connectionId)).FirstOrDefault(f => f.RemoteId == folderRemoteId);
        node.UnreadCount = updated?.UnreadCount ?? node.UnreadCount;
        node.TotalCount = updated?.TotalCount ?? node.TotalCount;
        if (CurrentFolder == node)
        {
            await RefreshCurrentFolderAsync();
        }
    }

    /// <summary>Shows a message (notification click): opens its folder and selects it.</summary>
    public async Task RevealAsync(Guid connectionId, string folderRemoteId, string remoteId)
    {
        var node = Accounts.SelectMany(a => a.AllFolders()).FirstOrDefault(f => f.Folder.ConnectionId == connectionId && f.Folder.RemoteId == folderRemoteId);
        if (node is null)
        {
            return;
        }

        if (CurrentFolder != node)
        {
            _revealMessage = remoteId;
            Tree.SelectedTreeItem = node;
            return;
        }

        await RefreshCurrentFolderAsync();
        SelectedEntry = _allMessages.FirstOrDefault(m => m.Summary.RemoteId == remoteId) ?? SelectedEntry;
    }

    private async Task RefreshCurrentFolderAsync()
    {
        if (CurrentFolder is not { } folder)
        {
            return;
        }

        // A search result list stays until the search is closed.
        if (IsSearchMode)
        {
            return;
        }

        var take = Math.Max(PageSize, _allMessages.Count);
        var summaries = await Task.Run(() => mail.GetMessagesAsync(folder.Folder, take: take));
        if (CurrentFolder != folder || IsSearchMode)
        {
            return;
        }

        await UpdateCountsAsync(folder);

        var existing = _allMessages.ToDictionary(m => m.Summary.RemoteId, StringComparer.Ordinal);
        var items = new List<MessageItemViewModel>(summaries.Count);
        foreach (var summary in summaries)
        {
            if (_leaving.Contains(LeavingKey(folder.Folder, summary.RemoteId)))
            {
                continue;
            }

            if (existing.TryGetValue(summary.RemoteId, out var item))
            {
                item.IsUnread = !summary.Flags.HasFlag(MessageFlags.Seen);
                item.IsFlagged = summary.Flags.HasFlag(MessageFlags.Flagged);
                item.Keywords = summary.Keywords ?? [];
                items.Add(item);
            }
            else
            {
                items.Add(new MessageItemViewModel(summary, folder));
            }
        }

        if (items.SequenceEqual(_allMessages))
        {
            return;
        }

        var selected = SelectedEntry as MessageItemViewModel;
        _refreshing = true;
        try
        {
            _allMessages = items;
            RebuildEntries();
            SelectedEntry = selected is not null && items.Contains(selected) ? selected : null;
        }
        finally
        {
            _refreshing = false;
        }

        // The open message was deleted or moved elsewhere.
        if (selected is not null && SelectedEntry is null && Compose is null)
        {
            ReadingPane = null;
        }
    }

    private static string FolderKey(MailFolder folder) => $"{folder.ConnectionId:N}|{folder.RemoteId}";

    private async Task LoadFolderAsync(MailFolderNode folder, string? messageToSelect)
    {
        EndSearch();
        if (CurrentFolder != folder)
        {
            _ = settings.SetAsync(SettingKeys.LastMailFolder, FolderKey(folder.Folder));
        }

        CurrentFolder = folder;
        var summaries = await Task.Run(() => mail.GetMessagesAsync(folder.Folder, take: PageSize));
        _allMessages = summaries.Where(s => !_leaving.Contains(LeavingKey(folder.Folder, s.RemoteId))).Select(s => new MessageItemViewModel(s, folder)).ToList();
        RebuildEntries();
        await UpdateCountsAsync(folder);

        SelectedEntry = messageToSelect is null ? null : _allMessages.FirstOrDefault(m => m.Summary.RemoteId == messageToSelect);
        if (SelectedEntry is null && Compose is null)
        {
            ReadingPane = null;
        }
    }

    // ---- Loading older mail -------------------------------------------------------------------------------------

    /// <summary>The list shows this many messages at a time; scrolling down loads the next ones (settable for tests).</summary>
    internal static int PageSize { get; set; } = 500;

    private int _storedCount;

    /// <summary>"1500 von 8200 Nachrichten" below the list.</summary>
    [ObservableProperty]
    public partial string? LoadedText { get; set; }

    /// <summary>More messages than shown: in the local store or still on the server.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoadMoreCommand))]
    public partial bool HasMore { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoadMoreCommand))]
    public partial bool IsLoadingMore { get; set; }

    private async Task UpdateCountsAsync(MailFolderNode folder)
    {
        _storedCount = await Task.Run(() => mail.CountStoredAsync(folder.Folder));
        var total = (await mail.GetFoldersAsync(folder.Folder.ConnectionId)).FirstOrDefault(f => f.RemoteId == folder.Folder.RemoteId)?.TotalCount ?? 0;
        total = Math.Max(total, _storedCount);
        HasMore = !IsSearchMode && (_allMessages.Count < _storedCount || _storedCount < total);
        _totalCount = IsSearchMode ? 0 : total;
        UpdateLoadedText();
    }

    private int _totalCount;
    private int _shownCount;

    // With "nur ungelesene" on, the line says so: the filter is easily overlooked, and mail seemed to be missing.
    private void UpdateLoadedText() =>
        LoadedText = _totalCount == 0 ? null
            : ShowUnreadOnly ? F("Nur ungelesene: {0:N0} von {1:N0} Nachrichten", _shownCount, _totalCount)
            : F("{0:N0} von {1:N0} Nachrichten", _allMessages.Count, _totalCount);

    /// <summary>The next messages: from the local store first, then older ones from the server.</summary>
    [RelayCommand(CanExecute = nameof(CanLoadMore))]
    private async Task LoadMoreAsync()
    {
        if (CurrentFolder is not { } folder || IsSearchMode)
        {
            return;
        }

        IsLoadingMore = true;
        try
        {
            if (_allMessages.Count >= _storedCount)
            {
                await Task.Run(() => mail.LoadOlderAsync(folder.Account.Connection, folder.Folder, PageSize));
            }

            var skip = _allMessages.Count;
            var more = await Task.Run(() => mail.GetMessagesAsync(folder.Folder, skip, PageSize));
            if (CurrentFolder != folder || IsSearchMode)
            {
                return;
            }

            var known = _allMessages.Select(m => m.Summary.RemoteId).ToHashSet(StringComparer.Ordinal);
            var selected = SelectedEntry;
            _refreshing = true;
            try
            {
                _allMessages = [.. _allMessages, .. more.Where(m => known.Add(m.RemoteId)).Select(m => new MessageItemViewModel(m, folder))];
                RebuildEntries();
                SelectedEntry = selected;
            }
            finally
            {
                _refreshing = false;
            }

            await UpdateCountsAsync(folder);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Report(T("Ältere Nachrichten konnten nicht geladen werden"), ex);
        }
        finally
        {
            IsLoadingMore = false;
        }
    }

    private bool CanLoadMore() => HasMore && !IsLoadingMore;

    // ---- Out of office: "Abwesenheitsnotiz aktiv" under the accounts that answer automatically ------------------------

    private IReadOnlySet<Guid> _autoReplyBadges = new HashSet<Guid>();

    public void ShowAutoReplyBadges(IReadOnlySet<Guid> activeConnections)
    {
        ArgumentNullException.ThrowIfNull(activeConnections);
        _autoReplyBadges = activeConnections;
        foreach (var node in Accounts)
        {
            node.HasAutoReply = activeConnections.Contains(node.Connection.Id);
        }
    }

    // ---- Search (on the server: MailSearchViewModel; here the list shows its hits) ---------------------------------

    private MailSearchViewModel? _search;

    public MailSearchViewModel Search => _search ??= new MailSearchViewModel(mail, searchIndex, this);

    /// <summary>The list shows search results (from the server), not a folder.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ListTitle), nameof(ShowServerSearchHint))]
    public partial bool IsSearchMode { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ListTitle))]
    public partial string? SearchTitle { get; set; }

    public string ListTitle => IsSearchMode ? SearchTitle ?? T("Suchergebnisse") : CurrentFolder?.Name ?? string.Empty;

    /// <summary>Under the quick search's results (from this device): offer the server too.</summary>
    public bool ShowServerSearchHint => IsSearchMode && Search.CanAskServer;

    IReadOnlyList<MailAccountNode> IMailSearchHost.SearchAccounts => Accounts;

    void IMailSearchHost.ShowSearchResults(IReadOnlyList<MessageItemViewModel> hits, string title, string? keepTerm)
    {
        _refreshing = true;
        try
        {
            IsSearchMode = true;
            SearchTitle = title;
            SearchText = keepTerm ?? string.Empty;
            _allMessages = [.. hits];
            SelectedMessages = [];
            RebuildEntries();
            SelectedEntry = null;
        }
        finally
        {
            _refreshing = false;
        }

        if (Compose is null)
        {
            ReadingPane = null;
        }

        HasMore = false;
        _totalCount = 0;
        LoadedText = null;
    }

    void IMailSearchHost.ReportSearchFailure(Exception error) => Report(T("Suche fehlgeschlagen"), error);

    void IMailSearchHost.ShowStatus(string message) => StatusMessage?.Invoke(this, message);

    void IMailSearchHost.EndQuickSearch() => _ = CloseSearchAsync();

    /// <summary>Back from the results to the folder.</summary>
    [RelayCommand]
    private async Task CloseSearchAsync()
    {
        IsSearchMode = false;
        SearchTitle = null;
        if (Search.Close())
        {
            SearchText = string.Empty;
        }

        if (CurrentFolder is { } folder)
        {
            await LoadFolderAsync(folder, null);
        }
    }

    private void EndSearch()
    {
        IsSearchMode = false;
        SearchTitle = null;
        Search.SearchInfo = null;
    }

    private async Task OpenMessageAsync(MessageItemViewModel message)
    {
        if (FolderOf(message) is not { } folder)
        {
            return;
        }

        if (_readingCts is not null)
        {
            await _readingCts.CancelAsync();
            _readingCts.Dispose();
        }

        _readingCts = new CancellationTokenSource();
        var token = _readingCts.Token;
        _opened = null;
        ReadingPane = ReadingPaneViewModel.Loading(message.Summary);
        LinkedNotesText = null;
        _ = LoadLinkedNotesAsync(message.Summary);

        try
        {
            // Where the time goes when a mail is slow to show: in the log, per step.
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var (task, prepared) = Prepared(folder, message.Summary);
            var opened = _opened = await task.WaitAsync(token);
            var secured = watch.ElapsedMilliseconds;
            var view = await ViewForAsync(message.Summary, opened, await IsRemoteContentAllowedAsync(message.Summary));
            var checkedAt = watch.ElapsedMilliseconds;
            if (token.IsCancellationRequested)
            {
                return;
            }

            ShowOpened(message.Summary, view);
            logger.LogInformation("Message opened in {Total} ms: loaded and S/MIME {Secure} ms{Prepared}, check {Check} ms, pane {Pane} ms",
                watch.ElapsedMilliseconds, secured, prepared ? " (prepared before)" : string.Empty, checkedAt - secured, watch.ElapsedMilliseconds - checkedAt);
            PrefetchAround(message);

            if (message.IsUnread)
            {
                switch (await GetMarkAsReadModeAsync())
                {
                    case MarkAsReadMode.OnSelect:
                        await SetReadAsync(message, read: true);
                        break;
                    case MarkAsReadMode.AfterDelay:
                        // Selecting another message cancels the token, so only a message really read gets marked.
                        await Task.Delay(ReadDelay, token);
                        if (SelectedMessage == message)
                        {
                            await SetReadAsync(message, read: true);
                        }

                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Loading message {RemoteId} failed", message.Summary.RemoteId);
            ReadingPane = ReadingPaneViewModel.Info(T("Die Nachricht konnte nicht geladen werden: ") + ex.Message);
        }
    }

    private static string PreparedKey(MailFolderNode folder, MessageSummary summary) =>
        folder.Folder.ConnectionId.ToString("N") + "\n" + folder.Folder.RemoteId + "\n" + summary.RemoteId;

    /// <summary>The message opened, from what was prepared or started now (true: prepared before). Never cancelled by
    /// switching on: what is started is finished and kept for coming back.</summary>
    private (Task<OpenedMessage> Task, bool Prepared) Prepared(MailFolderNode folder, MessageSummary summary)
    {
        var key = PreparedKey(folder, summary);
        lock (_prepared)
        {
            if (!_watchesCertificates)
            {
                _watchesCertificates = true;
                secureMime.CertificatesChanged += (_, _) => ForgetPrepared();
            }

            for (var node = _prepared.First; node is not null; node = node.Next)
            {
                if (node.Value.Key != key)
                {
                    continue;
                }

                var task = node.Value.Task;
                // A stale entry (the folder renumbered its messages) or a failed one: opened again.
                if (task.IsFaulted || task.IsCanceled
                    || (task.IsCompletedSuccessfully && summary.MessageId is { } id && task.Result.Readable.MessageId is { } kept && kept != id))
                {
                    _prepared.Remove(node);
                    break;
                }

                _prepared.Remove(node);
                _prepared.AddFirst(node);
                return (task, task.IsCompletedSuccessfully);
            }

            var connection = folder.Account.Connection;
            var mailFolder = folder.Folder;
            var remoteId = summary.RemoteId;
            // Checking signatures takes a moment of CPU: not on the UI thread, the reading pane stays responsive.
            var opening = Task.Run(async () => await secureMime.OpenAsync(await mail.GetMessageAsync(connection, mailFolder, remoteId)));
            _prepared.AddFirst((key, opening));
            while (_prepared.Count > PreparedCapacity)
            {
                _prepared.RemoveLast();
            }

            // Not kept: failures, and mails that could not be decrypted (a key imported later must count at once).
            _ = opening.ContinueWith(t =>
            {
                if (!t.IsCompletedSuccessfully || t.Result.Security.DecryptionError is not null)
                {
                    Forget(key);
                }
                else if (t.Result.Security.WasEncrypted && !summary.HasAttachments)
                {
                    LearnAttachments(mailFolder, remoteId, t.Result.Readable);
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return (opening, false);
        }
    }

    /// <summary>
    /// The server sees no attachments inside an encrypted mail: once decrypted (opened, or ahead of the click while
    /// in view), the paperclip is set and remembered, so "Nur mit Anhang" finds the mail too.
    /// </summary>
    private void LearnAttachments(MailFolder folder, string remoteId, MimeKit.MimeMessage readable)
    {
        try
        {
            if (MessageContent.From(readable).Attachments.Count == 0)
            {
                return;
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Reading the attachments of {RemoteId} failed", remoteId);
            return;
        }

        _ = mail.RememberAttachmentsAsync(folder, remoteId).ContinueWith(t => logger.LogWarning(t.Exception, "Remembering the attachments of {RemoteId} failed", remoteId),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        Avalonia.Threading.Dispatcher.UIThread.Post(() => ShowFoundAttachments(folder, remoteId));
    }

    private void ShowFoundAttachments(MailFolder folder, string remoteId)
    {
        foreach (var item in _allMessages.Concat(Entries.OfType<MessageItemViewModel>()))
        {
            if (item.Summary.RemoteId == remoteId && item.Folder?.Folder is { } itemFolder
                && itemFolder.ConnectionId == folder.ConnectionId && itemFolder.RemoteId == folder.RemoteId)
            {
                item.FoundAttachments = true;
            }
        }
    }

    private void Forget(string key)
    {
        lock (_prepared)
        {
            for (var node = _prepared.First; node is not null; node = node.Next)
            {
                if (node.Value.Key == key)
                {
                    _prepared.Remove(node);
                    return;
                }
            }
        }
    }

    /// <summary>Certificates changed (a key imported or removed): what was decrypted with the old ones is opened again.</summary>
    public void ForgetPrepared()
    {
        lock (_prepared)
        {
            _prepared.Clear();
        }
    }

    /// <summary>The neighbours of the open message, in the order arrow keys reach them.</summary>
    private void PrefetchAround(MessageItemViewModel message)
    {
        var index = Entries.IndexOf(message);
        if (index < 0)
        {
            return;
        }

        var around = new List<MessageItemViewModel>();
        foreach (var step in new[] { 1, -1, 2, 3, -2, 4 })
        {
            if (index + step >= 0 && index + step < Entries.Count && Entries[index + step] is MessageItemViewModel near)
            {
                around.Add(near);
            }
        }

        Prefetch(around, ref _prefetchAroundCts);
    }

    /// <summary>
    /// The signed and encrypted mails in view (the list reports them when it scrolls): checking and decrypting those
    /// is what takes long, so it happens ahead of the click.
    /// </summary>
    public void PrefetchVisible(IReadOnlyList<MessageItemViewModel> visible)
    {
        ArgumentNullException.ThrowIfNull(visible);
        Prefetch([.. visible.Where(m => m.Summary.Security != MessageSecurity.None).Take(12)], ref _prefetchVisibleCts);
    }

    // One at a time in the background; a newer request of the same kind replaces the one before (what already runs
    // is finished and kept).
    private void Prefetch(IReadOnlyList<MessageItemViewModel> messages, ref CancellationTokenSource? slot)
    {
        slot?.Cancel();
        slot?.Dispose();
        slot = new CancellationTokenSource();
        var token = slot.Token;
        var work = messages.Where(m => m.Summary.Size <= PrefetchMaxSize).Select(m => (Folder: FolderOf(m), m.Summary))
            .Where(w => w.Folder is not null).ToList();
        if (work.Count == 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            foreach (var (folder, summary) in work)
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }

                try
                {
                    await Prepared(folder!, summary).Task;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    logger.LogDebug(ex, "Message {RemoteId} not prepared ahead", summary.RemoteId);
                }
            }
        }, CancellationToken.None);
    }

    // "Bilder laden" is remembered per message (by its Message-ID): opened again, the pictures come at once.
    private const int RememberedRemoteContentLimit = 2000;
    private List<string>? _remoteContentAllowed;

    private static string RemoteContentKey(MessageSummary summary) => summary.MessageId ?? summary.Subject + "|" + summary.Date.ToUnixTimeSeconds();

    private async Task<List<string>> RemoteContentAllowedAsync()
    {
        if (_remoteContentAllowed is null)
        {
            _remoteContentAllowed = await settings.GetListAsync(SettingKeys.RemoteContentAllowed) ?? [];
        }

        return _remoteContentAllowed;
    }

    private async Task<bool> IsRemoteContentAllowedAsync(MessageSummary summary) =>
        (await RemoteContentAllowedAsync()).Contains(RemoteContentKey(summary));

    private async Task RememberRemoteContentAsync(MessageSummary summary)
    {
        var allowed = await RemoteContentAllowedAsync();
        var key = RemoteContentKey(summary);
        if (allowed.Contains(key))
        {
            return;
        }

        allowed.Add(key);
        if (allowed.Count > RememberedRemoteContentLimit)
        {
            allowed.RemoveRange(0, allowed.Count - RememberedRemoteContentLimit);
        }

        await settings.SetListAsync(SettingKeys.RemoteContentAllowed, allowed);
    }

    /// <summary>
    /// How an opened mail is shown: the privacy settings, its security check (on a background thread: links and
    /// contacts), and whether its pictures load right away.
    /// </summary>
    private async Task<MessageView> ViewForAsync(MessageSummary summary, OpenedMessage opened, bool loadedBefore)
    {
        var options = await privacy.GetAsync();
        var context = await privacy.ContextAsync();
        var assessment = await AssessAsync(opened, context);
        var allow = options.LoadsRemoteContent(opened.Readable.From.Mailboxes.FirstOrDefault(), loadedBefore, assessment.SenderForged);
        return new MessageView(options, assessment, allow);
    }

    // The security check of a mail is kept for a while: again only when it is older than that, when the contacts or
    // own addresses changed, the phishing list was updated, or the mail had to be opened again (other certificates).
    // Tied to the opened mail: it goes when that leaves the prepared ones.
    private static readonly TimeSpan AssessmentLifetime = TimeSpan.FromMinutes(15);
    private readonly ConditionalWeakTable<OpenedMessage, CheckedAssessment> _assessments = new();

    private sealed record CheckedAssessment(ThreatAssessment Assessment, AnalysisContext Context, (long, int) Phishing, DateTime At);

    private async Task<ThreatAssessment> AssessAsync(OpenedMessage opened, AnalysisContext context)
    {
        var phishing = (PhishingList.Shared.Version, PhishingList.Shared.Count);
        if (_assessments.TryGetValue(opened, out var kept) && ReferenceEquals(kept.Context, context) && kept.Phishing == phishing
            && DateTime.UtcNow - kept.At < AssessmentLifetime)
        {
            return kept.Assessment;
        }

        var assessment = await Task.Run(() => MessageAnalyzer.Analyze(opened.Readable, context, opened.Security));
        _assessments.AddOrUpdate(opened, new CheckedAssessment(assessment, context, phishing, DateTime.UtcNow));
        return assessment;
    }

    private void ShowOpened(MessageSummary summary, MessageView view)
    {
        if (_opened is not { } opened)
        {
            return;
        }

        ReadingPane = OfferContact(ReadingPaneViewModel.ForMessage(summary, opened, view, files, _imageClient, next =>
        {
            if (next.AllowRemoteContent && !view.AllowRemoteContent)
            {
                _ = RememberRemoteContentAsync(summary);
            }

            ShowOpened(summary, next);
        }, privacy.TrustAsync, privacy.HideSpamNoteAsync));
        if (SelectedMessage is { } shownItem && ReferenceEquals(shownItem.Summary, summary) && FolderOf(shownItem) is { } shownIn)
        {
            _ = OfferAttachmentRemovalAsync(ReadingPane, shownItem, shownIn, opened);
        }

        if (view.Assessment is { } assessment && Neruna.Core.Privacy.PrivacyStatistics.Current is { } statistics)
        {
            // Einstellungen → Datenschutz → Statistik: each mail once.
            _ = statistics.RecordMailAsync(opened.Readable.MessageId ?? summary.RemoteId, assessment, ReadingPane.HasTrackers ? ReadingPane.Trackers : 0, ReadingPane.HasBlockedRemoteContent);
        }

        if (_invitation is { } shown && shown.RemoteId == summary.RemoteId)
        {
            ReadingPane.Invitation = shown.Banner;
        }
        else if ((SelectedMessage is { } open ? FolderOf(open) : CurrentFolder) is { } folder && ITip.FromMessage(opened.Readable) is { } invitation)
        {
            _ = ShowInvitationAsync(summary, invitation, folder.Account.Account, ReadingPane);
        }
    }

    private async Task ShowInvitationAsync(MessageSummary summary, Invitation invitation, Account account, ReadingPaneViewModel pane)
    {
        var banner = new InvitationBannerViewModel(invitation, account, invitations, async done =>
        {
            CalendarChanged?.Invoke(this, EventArgs.Empty);
            if (done.Length > 0)
            {
                await TidyAnsweredInvitationAsync(summary, done);
            }
        });
        _invitation = (summary.RemoteId, banner);
        pane.Invitation = banner;

        try
        {
            await banner.LoadAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Checking the invitation {Uid} failed", invitation.Uid);
        }
    }

    // Once answered, the invitation mail goes to the trash (Einstellungen → Kalender) and the list moves on.
    private async Task TidyAnsweredInvitationAsync(MessageSummary summary, string done)
    {
        var message = _allMessages.FirstOrDefault(m => ReferenceEquals(m.Summary, summary));

        // Only into a trash folder: without one, deleting would be for good.
        if (message is null || FolderOf(message) is not { } folder || folder.Folder.Role == FolderRole.Trash
            || !await settings.GetBoolAsync(SettingKeys.DeleteAnsweredInvitations, fallback: true)
            || await mail.FindFolderAsync(folder.Folder.ConnectionId, FolderRole.Trash) is null)
        {
            StatusMessage?.Invoke(this, done);
            return;
        }

        if (await RunOnMessagesAsync([message], T("Einladung in den Papierkorb verschieben"), (connection, folder, ids) => mail.DeleteAsync(connection, folder, ids), removesMessages: true))
        {
            StatusMessage?.Invoke(this, done + T(" Die Einladung liegt im Papierkorb."));
        }
    }

    private void RebuildEntries()
    {
        var open = SelectedMessage; // before clearing: the list's selection goes with its items
        Entries.Clear();
        var query = SearchText.Trim();
        if (IsSearchMode && query == Search.ServerTerm)
        {
            query = string.Empty;
        }

        var messages = query.Length == 0 ? _allMessages : _allMessages.Where(m => m.Matches(query)).ToList();
        if (ShowUnreadOnly)
        {
            // The message being read stays, even though opening it marked it read.
            messages = [.. messages.Where(m => m.IsUnread || m == open)];
        }

        _shownCount = messages.Count;
        if (_totalCount > 0)
        {
            UpdateLoadedText();
        }

        // By date: grouped ("Heute", "Gestern" …); by sender, subject or size: one sorted list.
        var layout = ListLayout;
        if (layout.Sort == MailSort.Date)
        {
            var byDate = layout.Descending ? messages.OrderByDescending(m => m.Summary.Date) : messages.OrderBy(m => m.Summary.Date);
            foreach (var group in byDate.GroupBy(m => DateGroup.Of(m.Summary.Date)))
            {
                Entries.Add(new MessageGroupHeader(group.Key));
                foreach (var message in group)
                {
                    Entries.Add(message);
                }
            }
        }
        else
        {
            var comparer = StringComparer.Create(CultureInfo.CurrentCulture, ignoreCase: true);
            IOrderedEnumerable<MessageItemViewModel> sorted = layout.Sort switch
            {
                MailSort.From => layout.Descending ? messages.OrderByDescending(m => m.Sender, comparer) : messages.OrderBy(m => m.Sender, comparer),
                MailSort.Subject => layout.Descending ? messages.OrderByDescending(m => m.Subject, comparer) : messages.OrderBy(m => m.Subject, comparer),
                _ => layout.Descending ? messages.OrderByDescending(m => m.Summary.Size) : messages.OrderBy(m => m.Summary.Size),
            };
            foreach (var message in sorted.ThenByDescending(m => m.Summary.Date))
            {
                Entries.Add(message);
            }
        }

        OnPropertyChanged(nameof(HasMessages));
    }

    private void Report(string what, Exception ex)
    {
        logger.LogWarning(ex, "{Action}", what);
        StatusMessage?.Invoke(this, $"{what}: {ex.Message}");
    }

}

internal sealed partial class MailAccountNode : ObservableObject
{
    /// <summary>An Outlook data file: read only (copying out is possible, changing it is not).</summary>
    public bool IsReadOnly => Connection.ProviderId == Neruna.Core.Providers.ProviderIds.Pst;

    public MailAccountNode(Account account, ServiceConnection connection, List<MailFolderNode> folders)
    {
        Account = account;
        Connection = connection;
        Folders = new ObservableCollection<MailFolderNode>(folders);
        foreach (var folder in AllFolders())
        {
            folder.Account = this;
        }
    }

    public Account Account { get; }

    public ServiceConnection Connection { get; }

    public string Title => TitleOf(Account);

    public static string TitleOf(Account account) => account.Title;

    public ObservableCollection<MailFolderNode> Folders { get; }

    /// <summary>Remembered across restarts (see <see cref="MailViewModel"/>).</summary>
    [ObservableProperty]
    public partial bool IsExpanded { get; set; } = true;

    public string ExpansionKey => "account:" + Connection.Id.ToString("N");

    /// <summary>Right-click on the account → Farbe: the same choices as in Einstellungen → Konten.</summary>
    public IReadOnlyList<AccountColorChoice> ColorChoices { get; set; } = [];

    /// <summary>The account's color as a light tint behind it and its folders (none: null).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccountTint))]
    public partial Avalonia.Media.IBrush? Tint { get; set; }

    public Avalonia.Media.IBrush? AccountTint => Tint;

    partial void OnTintChanged(Avalonia.Media.IBrush? value)
    {
        foreach (var folder in AllFolders())
        {
            folder.TintChanged();
        }
    }

    /// <summary>Just added, first sync still running.</summary>
    [ObservableProperty]
    public partial bool IsSettingUp { get; set; }

    /// <summary>The out-of-office reply is on: "Abwesend" next to the account.</summary>
    [ObservableProperty]
    public partial bool HasAutoReply { get; set; }

    public IEnumerable<MailFolderNode> AllFolders() => Folders.SelectMany(f => f.SelfAndDescendants());
}

/// <summary>"Favoriten" at the top of the folder tree: folders of any account the user picked (e.g. all inboxes).</summary>
internal sealed partial class FavoritesNode : ObservableObject
{
    public string Title { get; } = T("Favoriten");

    public ObservableCollection<FavoriteFolderNode> Items { get; } = [];

    [ObservableProperty]
    public partial bool IsExpanded { get; set; } = true;
}

/// <summary>A folder shown under "Favoriten": name and unread count of the real folder, plus its account.</summary>
internal sealed partial class FavoriteFolderNode : ObservableObject
{
    public FavoriteFolderNode(MailFolderNode target)
    {
        Target = target;
        target.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MailFolderNode.UnreadCount))
            {
                OnPropertyChanged(nameof(UnreadText));
                OnPropertyChanged(nameof(HasUnread));
            }
        };
    }

    public MailFolderNode Target { get; }

    public MailFolder Folder => Target.Folder;

    public string Name => Target.Name;

    public string AccountTitle => Target.Account.Title;

    public bool HasUnread => Target.HasUnread;

    public string UnreadText => Target.UnreadText;

    /// <summary>For the tree's expansion binding (a favourite has no children).</summary>
    [ObservableProperty]
    public partial bool IsExpanded { get; set; }
}

internal sealed partial class MailFolderNode(MailFolder folder) : ObservableObject
{
    /// <summary>Trash and junk can be emptied.</summary>
    public bool CanEmpty => Folder.Role is FolderRole.Trash or FolderRole.Junk;

    /// <summary>Also listed under "Favoriten" (the context menu offers adding or removing).</summary>
    [ObservableProperty]
    public partial bool IsFavorite { get; set; }

    /// <summary>Set by <see cref="MailAccountNode"/> when the tree is attached.</summary>
    public MailAccountNode Account { get; set; } = null!;

    /// <summary>The account's color behind the folder (Einstellungen → Konten → ⋯ → Farbe in der Ordnerliste).</summary>
    public Avalonia.Media.IBrush? AccountTint => Account?.Tint;

    internal void TintChanged() => OnPropertyChanged(nameof(AccountTint));

    public MailFolder Folder { get; } = folder;

    /// <summary>Own folders can be renamed and deleted; inbox, sent, trash and the other system folders not.</summary>
    public bool CanManage => Folder.Role == FolderRole.None;

    [ObservableProperty]
    public partial bool IsExpanded { get; set; } = true;

    public string ExpansionKey => Folder.ConnectionId.ToString("N") + "|" + Folder.RemoteId;

    /// <summary>Special folders get familiar German names, whatever the server calls them (INBOX, Sent, Trash …).</summary>
    public string Name => DisplayName(Folder);

    public static string DisplayName(MailFolder folder) => MailFolderTree.DisplayName(folder);

    public ObservableCollection<MailFolderNode> Children { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UnreadText), nameof(HasUnread))]
    public partial int UnreadCount { get; set; } = folder.UnreadCount;

    public bool HasUnread => UnreadCount > 0 && Folder.Role is not (FolderRole.Sent or FolderRole.Drafts);

    /// <summary>All messages of the folder: for "Entwürfe" the number of drafts (they are stored as read).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UnreadText))]
    public partial int TotalCount { get; set; } = folder.TotalCount;

    /// <summary>" (3)" after the folder name: unread messages, in "Entwürfe" the drafts; empty when there are none.</summary>
    public string UnreadText => HasUnread ? $" ({UnreadCount.ToString(CultureInfo.CurrentCulture)})"
        : Folder.Role == FolderRole.Drafts && TotalCount > 0 ? $" ({TotalCount.ToString(CultureInfo.CurrentCulture)})"
        : string.Empty;

    public IEnumerable<MailFolderNode> SelfAndDescendants() => Children.SelectMany(c => c.SelfAndDescendants()).Prepend(this);
}

internal abstract class MessageListEntry : ObservableObject
{
    public abstract bool IsSelectable { get; }
}

internal sealed class MessageGroupHeader(string title) : MessageListEntry
{
    public string Title { get; } = title;

    public override bool IsSelectable => false;
}

internal sealed partial class MessageItemViewModel(MessageSummary summary, MailFolderNode? folder = null) : MessageListEntry
{
    public MessageSummary Summary { get; } = summary;

    /// <summary>The folder the message is in – for search results from several folders, each its own.</summary>
    public MailFolderNode? Folder { get; } = folder;

    /// <summary>Shown in search results: "Posteingang · anna@example.com".</summary>
    public string? FolderText { get; init; }

    public bool ShowFolder => FolderText is not null;

    public override bool IsSelectable => true;

    /// <summary>Who the message is from – in "Gesendet" and "Entwürfe" (always from oneself) whom it goes to: "An: Lea Keller, Marco".</summary>
    public string Sender => ShowsRecipients(Folder) && Summary.To.Count > 0 ? F("An: {0}", Correspondent) : Correspondent;

    /// <summary>The same without "An:" – for the table, whose column head already says "An".</summary>
    public string Correspondent => ShowsRecipients(Folder) && Summary.To.Count > 0
        ? string.Join(", ", Summary.To.Select(a => MailPreview.OneLine(a.DisplayText)))
        : MailPreview.OneLine(Summary.From?.DisplayText) is { Length: > 0 } from ? from : T("(unbekannt)");

    internal static bool ShowsRecipients(MailFolderNode? folder) => folder?.Folder.Role is FolderRole.Sent or FolderRole.Drafts;

    public string Subject => MailPreview.OneLine(Summary.Subject) is { Length: > 0 } subject ? subject : T("(kein Betreff)");

    public string Preview => MailPreview.Clean(Summary.Preview) is { Length: > 0 } preview
        ? preview
        : IsEncrypted ? T("Verschlüsselte Nachricht – Inhalt wird beim Öffnen entschlüsselt") : string.Empty;

    public bool HasAttachments => Summary.HasAttachments || FoundAttachments;

    /// <summary>Decrypting showed attachments the server could not see (the list and the search are told the same).</summary>
    public bool FoundAttachments
    {
        get;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(HasAttachments));
            }
        }
    }

    public bool IsSigned => Summary.Security.HasFlag(MessageSecurity.Signed);

    public bool IsEncrypted => Summary.Security.HasFlag(MessageSecurity.Encrypted);

    public string TimeText => DateGroup.ShortTime(Summary.Date);

    /// <summary>In the table: date and time in full ("15.10.2026 17:12").</summary>
    public string DateText => Summary.Date.LocalDateTime.ToString("g", CultureInfo.CurrentCulture);

    /// <summary>In the table: "12 KB", "1.4 MB".</summary>
    public string SizeText => Summary.Size switch
    {
        <= 0 => string.Empty,
        < 1024 * 1024 => $"{Math.Max(1, Summary.Size / 1024)} KB",
        _ => (Summary.Size / 1024.0 / 1024.0).ToString("0.0", CultureInfo.CurrentCulture) + " MB",
    };

    [ObservableProperty]
    public partial bool IsUnread { get; set; } = !summary.Flags.HasFlag(MessageFlags.Seen);

    [ObservableProperty]
    public partial bool IsFlagged { get; set; } = summary.Flags.HasFlag(MessageFlags.Flagged);

    /// <summary>Answered (IMAP \Answered) – also when answered with another mail program.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOnlyForwarded))]
    public partial bool IsAnswered { get; set; } = summary.Flags.HasFlag(MessageFlags.Answered);

    /// <summary>Forwarded (IMAP keyword $Forwarded).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOnlyForwarded))]
    public partial bool IsForwarded { get; set; } = summary.Flags.HasFlag(MessageFlags.Forwarded);

    /// <summary>The table has one place for both: answered shows the reply arrow, forwarded only the forward arrow.</summary>
    public bool IsOnlyForwarded => IsForwarded && !IsAnswered;

    /// <summary>The table has one place for both: encrypted shows the lock, signed only the certificate.</summary>
    public bool IsOnlySigned => IsSigned && !IsEncrypted;

    /// <summary>The tags offered (own and the organisation's); set by the mail page, which refreshes the items.</summary>
    internal static IReadOnlyList<MailTag> KnownTags { get; set; } = MailTagService.Defaults;

    /// <summary>Keywords/categories on the server; only those of a known tag show.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Tags), nameof(HasTags))]
    public partial IReadOnlyList<string> Keywords { get; set; } = summary.Keywords ?? [];

    public IReadOnlyList<MailTag> Tags => [.. KnownTags.Where(Has)];

    public bool HasTags => Tags.Count > 0;

    public bool Has(MailTag tag) => Keywords.Any(tag.Matches);

    public void RefreshTags()
    {
        OnPropertyChanged(nameof(Tags));
        OnPropertyChanged(nameof(HasTags));
    }

    public bool Matches(string query) =>
        Subject.Contains(query, StringComparison.CurrentCultureIgnoreCase)
        || Sender.Contains(query, StringComparison.CurrentCultureIgnoreCase)
        || (Summary.From?.Address.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
        || Preview.Contains(query, StringComparison.CurrentCultureIgnoreCase);
}

internal static class DateGroup
{
    public static string Of(DateTimeOffset date)
    {
        var day = date.LocalDateTime.Date;
        var today = DateTime.Today;
        var startOfWeek = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));

        if (day >= today)
        {
            return T("Heute");
        }

        if (day == today.AddDays(-1))
        {
            return T("Gestern");
        }

        if (day >= startOfWeek)
        {
            return T("Diese Woche");
        }

        return day >= startOfWeek.AddDays(-7) ? T("Letzte Woche") : T("Älter");
    }

    public static string ShortTime(DateTimeOffset date)
    {
        var local = date.LocalDateTime;
        if (local.Date == DateTime.Today)
        {
            return local.ToString("HH:mm", CultureInfo.CurrentCulture);
        }

        return local.Date > DateTime.Today.AddDays(-7)
            ? local.ToString("ddd HH:mm", CultureInfo.CurrentCulture)
            : local.ToString("d", CultureInfo.CurrentCulture);
    }
}

/// <summary>Where the advanced search looks: one folder (with or without its subfolders) or all folders of an account.</summary>
internal sealed record SearchScope(string Label, MailAccountNode Account, MailFolderNode? Folder)
{
    public bool IsAccount => Folder is null;

    public IReadOnlyList<MailFolderNode> Folders(bool withSubfolders) =>
        Folder is null ? Account.AllFolders().ToList()
        : withSubfolders ? [Folder, .. Descendants(Folder)]
        : [Folder];

    public string Describe(bool withSubfolders) =>
        Folder is null ? F("allen Ordnern von {0}", Account.Title)
        : withSubfolders && Folder.Children.Count > 0 ? F("{0} und Unterordnern", Folder.Name)
        : Folder.Name;

    /// <summary>Per account: "Alle Ordner", then its folders indented by depth.</summary>
    public static IReadOnlyList<SearchScope> For(IEnumerable<MailAccountNode> accounts)
    {
        var result = new List<SearchScope>();
        foreach (var account in accounts)
        {
            result.Add(new SearchScope(F("Alle Ordner – {0}", account.Title), account, null));
            void Add(IEnumerable<MailFolderNode> folders, int depth)
            {
                foreach (var folder in folders)
                {
                    result.Add(new SearchScope(new string(' ', 4 * depth) + folder.Name, account, folder));
                    Add(folder.Children, depth + 1);
                }
            }

            Add(account.Folders, 1);
        }

        return result;
    }

    private static IEnumerable<MailFolderNode> Descendants(MailFolderNode folder) =>
        folder.Children.SelectMany(c => (IEnumerable<MailFolderNode>)[c, .. Descendants(c)]);
}

/// <summary>Save someone from a mail as a contact: the address, the mail (for its signature; null for a recipient) and
/// what to do once saved.</summary>
internal sealed record ContactFromMail(MailAddress Address, MimeKit.MimeMessage? Message, Action Saved);
