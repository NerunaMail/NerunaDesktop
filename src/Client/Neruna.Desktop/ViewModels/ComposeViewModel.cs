using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Avalonia.Threading;
using MimeKit;
using MimeKit.Utils;
using Neruna.Core;
using Neruna.Core.Accounts;
using Neruna.Core.Contacts;
using Neruna.Core.Mail;
using Neruna.Core.Security;
using Neruna.Desktop.Editor;
using Neruna.Desktop.Infrastructure;
using static Neruna.Core.Localization.Texts;

namespace Neruna.Desktop.ViewModels;

/// <summary>
/// Writing a mail, inline in the reading pane or in its own window. The body is edited as HTML
/// (<see cref="HtmlEditor"/>); the toolbar here drives it and mirrors the formatting at the caret.
/// </summary>
internal sealed partial class ComposeViewModel : ViewModelBase
{
    private static readonly TimeSpan AutosaveInterval = TimeSpan.FromSeconds(30);

    private readonly MailController _mail;
    private Account _account;
    private ServiceConnection _connection;
    private readonly IFileService _files;
    private ComposeDraft _draft;
    private readonly SecureMimeService _secureMime;
    private readonly ISettingsStore _settings;
    private readonly SignatureService _signatures;
    private readonly ComposeKind _kind;
    private IHtmlEditor? _editor;
    private bool _autoEncrypt;
    private bool _encryptChosen;
    private SecureMethod? _methodChoice;
    private readonly HashSet<string> _keysLookedUp = new(StringComparer.OrdinalIgnoreCase);
    private bool _settingEncrypt;
    private bool _initialized;
    private int _recipientVersion;

    // The signature in the mail (known: chosen here or placed automatically; unknown in a draft opened again) and
    // whether the user picked it – then a change of recipients no longer swaps it.
    private Signature? _signature;
    private bool _signatureKnown;
    private bool _signatureChosen;
    private int _signatureVersion;
    private ComposeDraft? _editorDraft;
    private bool _parked;
    private readonly HashSet<IHtmlEditor> _wired = [];

    // Drafts: the saved copy in "Entwürfe", replaced on every save. Edits are counted; a save records the count it
    // captured, so changes typed while saving are not mistaken for saved.
    private readonly string _messageId;
    private readonly DispatcherTimer _autosave;
    private string? _draftRemoteId;
    private int _changes;
    private int _savedChanges;
    private bool _saving;
    private bool _finished;

    public ComposeViewModel(
        MailController mail,
        Account account,
        ServiceConnection connection,
        ComposeDraft draft,
        IFileService files,
        SecureMimeService secureMime,
        ISettingsStore settings,
        SignatureService signatures,
        ComposeKind kind,
        bool encrypt,
        bool isWindow = false,
        IReadOnlyList<(Account Account, ServiceConnection Connection)>? accounts = null)
    {
        _signatures = signatures;
        _kind = kind;
        Formatting = new FormattingViewModel(files);
        Formatting.PropertyChanged += OnFormattingChanged;
        Formatting.Problem += (_, message) => Error = message;
        _mail = mail;
        _account = account;
        _connection = connection;
        _files = files;
        _draft = draft;
        _secureMime = secureMime;
        _settings = settings;
        Encrypt = encrypt;
        IsWindow = isWindow;
        // Every address of every mail account; this account's first (its own, then its aliases).
        var others = (accounts ?? []).Where(a => a.Account.Id != account.Id);
        Senders = [.. new[] { (Account: account, Connection: connection) }.Concat(others)
            .SelectMany(a => SendersOf(a.Account, a.Connection).Select(i => new SenderChoice(a.Account, a.Connection, i)))];
        _sender = Senders.FirstOrDefault(c => c.Account.Id == account.Id && string.Equals(c.Identity.Email, draft.From, StringComparison.OrdinalIgnoreCase))
                  ?? Senders.FirstOrDefault(c => c.Account.Id == account.Id)
                  ?? new SenderChoice(account, connection, new MailIdentity(account.EmailAddress ?? string.Empty, account.DisplayName));
        foreach (var choice in Senders)
        {
            choice.ShowAccount = Senders.Any(c => c.Account.Id != choice.Account.Id) && !string.Equals(choice.Identity.Email, choice.Account.Title, StringComparison.OrdinalIgnoreCase);
        }
        To = draft.To;
        Cc = draft.Cc;
        Bcc = draft.Bcc;
        ShowBcc = draft.Bcc.Trim().Length > 0;
        ShowCc = draft.Cc.Trim().Length > 0;
        Subject = draft.Subject;
        foreach (var attachment in draft.Attachments)
        {
            Attachments.Add(new ComposeAttachment(MessageContent.FileNameOf(attachment), attachment));
        }

        _draftRemoteId = draft.DraftRemoteId;
        // A draft that is only on this device so far (opened from "Entwürfe", or taken over from the inline form):
        // its copy is this form's from now on.
        if (LocalDraftStore.TryKey(_draftRemoteId, out var localKey) && mail.LocalDrafts is { } localDrafts)
        {
            localDrafts.Adopt(localKey);
            _localKey = localKey;
            _hasLocalCopy = localDrafts.Exists(localKey);
        }

        _messageId = draft.MessageId ?? Neruna.Core.Privacy.OutgoingMail.NewMessageId(draft.From);
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(To) or nameof(Cc) or nameof(Bcc) or nameof(Subject) or nameof(From))
            {
                MarkChanged();
            }
        };
        Attachments.CollectionChanged += (_, _) =>
        {
            MarkChanged();
            _ = CheckPdfProtectionAsync();
            ScheduleReminderCheck();
        };
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(To) or nameof(Cc) or nameof(Bcc))
            {
                _ = CheckPdfProtectionAsync();
            }
        };

        _autosave = new DispatcherTimer { Interval = AutosaveInterval };
        _autosave.Tick += async (_, _) =>
        {
            if (IsDirty)
            {
                await SaveDraftCoreAsync();
            }
        };
        _autosave.Start();
    }

    /// <summary>The AI bar ("Schreiben", "Verbessern" …); null without AI (tests).</summary>
    public ComposeAiViewModel? Ai { get; set; }

    /// <summary>The editor once attached (the AI reads and replaces text through it).</summary>
    internal IHtmlEditor? Editor => _editor;

    /// <summary>"Rückgängig" in the text (also Ctrl+Z in the editor itself); disabled with nothing to undo.</summary>
    [RelayCommand(CanExecute = nameof(CanUndo))]
    private Task UndoAsync() => UndoInTextAsync(redo: false);

    /// <summary>"Wiederherstellen" (also Ctrl+Y in the editor itself).</summary>
    [RelayCommand(CanExecute = nameof(CanRedo))]
    private Task RedoAsync() => UndoInTextAsync(redo: true);

    // The button takes the focus: on in the text afterwards.
    private async Task UndoInTextAsync(bool redo)
    {
        if (_editor is { } editor)
        {
            editor.FocusEditor();
            await editor.UndoAsync(redo);
        }
    }

    private bool CanUndo() => Formatting.CanUndo;

    private bool CanRedo() => Formatting.CanRedo;

    /// <summary>"Mehr → KI" in a narrow form (the button is in the bar otherwise).</summary>
    [RelayCommand]
    private void ToggleAi()
    {
        if (Ai is { } ai)
        {
            ai.IsOpen = !ai.IsOpen;
        }
    }

    /// <summary>"Mehr → Signieren".</summary>
    [RelayCommand]
    private void ToggleSign() => Sign = !Sign;

    /// <summary>"Mehr → Verschlüsseln".</summary>
    [RelayCommand]
    private void ToggleEncrypt() => Encrypt = !Encrypt;

    /// <summary>"Mehr → Verfahren": "auto", "smime" or "pgp".</summary>
    [RelayCommand]
    private async Task ChooseMethodAsync(string? choice)
    {
        _methodChoice = choice switch
        {
            "smime" => SecureMethod.SMime,
            "pgp" => SecureMethod.Pgp,
            _ => null,
        };
        OnPropertyChanged(nameof(MethodIsAuto));
        OnPropertyChanged(nameof(MethodIsSmime));
        OnPropertyChanged(nameof(MethodIsPgp));
        await RefreshSignAsync();
        ScheduleEncryptionCheck();
    }

    public bool MethodIsAuto => _methodChoice is null;

    public bool MethodIsSmime => _methodChoice == SecureMethod.SMime;

    public bool MethodIsPgp => _methodChoice == SecureMethod.Pgp;

    /// <summary>The sender has both an S/MIME certificate and a PGP key: «Mehr» offers to choose the method.</summary>
    [ObservableProperty]
    public partial bool HasBothMethods { get; set; }

    /// <summary>The method signing and encryption use now (chosen, or the one that suits sender and recipients).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SignHint), nameof(SignBadgeHint))]
    public partial SecureMethod Method { get; set; }

    private string MethodName => Method == SecureMethod.Pgp ? "PGP" : "S/MIME";

    private string ByMethod(string smime, string pgp) => Method == SecureMethod.Pgp ? pgp : smime;

    /// <summary>"Mehr → Rechtschreibsprache: Deutsch (Schweiz)": the language of this mail's spell check at a glance.</summary>
    public string SpellLanguageHeader => F("Rechtschreibsprache: {0}", Formatting.SpellLanguage.Name);

    /// <summary>The languages to choose in "Mehr → Rechtschreibsprache", the current one checked.</summary>
    public IReadOnlyList<SpellLanguageMenuItem> SpellLanguageMenu => _spellLanguageMenu ??=
        [.. FormattingViewModel.SpellLanguageChoices.Select(l => new SpellLanguageMenuItem(l, ChooseSpellLanguageCommand) { IsChecked = l == Formatting.SpellLanguage })];

    private IReadOnlyList<SpellLanguageMenuItem>? _spellLanguageMenu;

    public static bool CanChooseSpellLanguage => FormattingViewModel.CanChooseSpellLanguage;

    [RelayCommand]
    private void ChooseSpellLanguage(SpellLanguage language) => Formatting.SpellLanguage = language;

    private void OnFormattingChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(FormattingViewModel.CanUndo):
                UndoCommand.NotifyCanExecuteChanged();
                break;
            case nameof(FormattingViewModel.CanRedo):
                RedoCommand.NotifyCanExecuteChanged();
                break;
            case nameof(FormattingViewModel.SpellLanguage):
                OnPropertyChanged(nameof(SpellLanguageHeader));
                foreach (var item in _spellLanguageMenu ?? [])
                {
                    item.IsChecked = item.Language == Formatting.SpellLanguage;
                }

                break;
        }
    }

    /// <summary>The address books, for completing An/Cc and the contact picker (none in tests).</summary>
    public RecipientDirectory? Recipients { get; init; }

    /// <summary>Toolbar with or without text below the icons (Einstellungen → Design), as in the reading pane.</summary>
    public Neruna.Desktop.Infrastructure.UiPreferences? Preferences
    {
        get;
        init
        {
            field = value;
            if (value is not null)
            {
                value.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(UiPreferences.ToolbarLabels))
                    {
                        OnPropertyChanged(nameof(ShowToolLabels));
                    }
                };
            }
        }
    }

    /// <summary>Text below the icons of the big buttons: as set, and only while the width allows it.</summary>
    public bool ShowToolLabels => (Preferences?.ToolbarLabels ?? true) && !CompactBar;

    /// <summary>Adds chosen contacts/groups to An, Cc or Bcc; addresses already in the field are not added twice.</summary>
    public void AddRecipients(RecipientField target, IEnumerable<RecipientEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var field = (target switch { RecipientField.Cc => Cc, RecipientField.Bcc => Bcc, _ => To }) ?? string.Empty;
        var present = InternetAddressList.TryParse(field, out var parsed)
            ? parsed.Mailboxes.Select(m => m.Address).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var added = entries.SelectMany(e => e.Addresses)
            .Where(a => present.Add(a.Address))
            .Select(RecipientEntry.Format)
            .ToList();
        if (added.Count == 0)
        {
            return;
        }

        var head = field.TrimEnd().TrimEnd(',', ';').TrimEnd();
        var text = (head.Length == 0 ? string.Empty : head + ", ") + string.Join(", ", added);
        switch (target)
        {
            case RecipientField.Cc:
                Cc = text;
                break;
            case RecipientField.Bcc:
                Bcc = text;
                break;
            default:
                To = text;
                break;
        }
    }

    /// <summary>A draft was stored in or removed from "Entwürfe" (the mail page refreshes that folder).</summary>
    public event EventHandler? DraftChanged;

    /// <summary>Messages for the status bar, also after the compose form is gone (saving on leave).</summary>
    public event EventHandler<string>? Notice;

    /// <summary>Identifies the draft across saves (one form per draft).</summary>
    public string MessageId => _messageId;

    /// <summary>Typed since the last saved draft.</summary>
    public bool IsDirty => _changes != _savedChanges;

    /// <summary>Sent, discarded or left: nothing more to save.</summary>
    public bool IsFinished => _finished;

    /// <summary>"Entwurf gespeichert um 10:42" next to the buttons.</summary>
    [ObservableProperty]
    public partial string? DraftStatus { get; set; }

    /// <summary>
    /// How much of the toolbar fits beside "Senden" (set by the view from its width): 0 everything with text, 1 small
    /// buttons without text, 2 Textvorlage/Signatur/KI in "Mehr", 3 also Rückgängig/Wiederherstellen in "Mehr".
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CompactBar), nameof(ToolsInBar), nameof(UndoInBar), nameof(ShowToolLabels))]
    public partial int ToolbarLevel { get; set; }

    public bool CompactBar => ToolbarLevel >= 1;

    public bool ToolsInBar => ToolbarLevel < 2;

    public bool UndoInBar => ToolbarLevel < 3;

    /// <summary>"Entwurf gespeichert um …" fits beside the buttons; otherwise it is the first line of "Mehr".</summary>
    [ObservableProperty]
    public partial bool DraftStatusInBar { get; set; } = true;

    /// <summary>A narrow form (the reading pane beside a list): the sender shown with its address only.</summary>
    [ObservableProperty]
    public partial bool IsNarrow { get; set; }

    /// <summary>Carries unsaved edits over when the draft moves to its own window.</summary>
    public void MarkChanged() => _changes++;

    /// <summary>Raised with true after sending, false when discarded.</summary>
    public event EventHandler<bool>? Closed;

    /// <summary>"Optionen → Übermittlungsbestätigung": the server reports when the mail was delivered (if it can).</summary>
    [ObservableProperty]
    public partial bool RequestDeliveryReceipt { get; set; }

    /// <summary>"Optionen → Lesebestätigung": the recipient's program is asked to confirm reading (the recipient decides).</summary>
    [ObservableProperty]
    public partial bool RequestReadReceipt { get; set; }

    // The two checkable menu items do not tick themselves.
    [RelayCommand]
    private void ToggleDeliveryReceipt() => RequestDeliveryReceipt = !RequestDeliveryReceipt;

    [RelayCommand]
    private void ToggleReadReceipt() => RequestReadReceipt = !RequestReadReceipt;

    /// <summary>The message went out (its recipients are kept in "Verwendete Adressen").</summary>
    public event EventHandler<MimeMessage>? Sent;

    /// <summary>Runs once the message is sent (a reply or forward marks its original).</summary>
    public Func<Task>? AfterSent { get; set; }

    /// <summary>The user wants this draft in its own window (state is captured with <see cref="CaptureAsync"/>).</summary>
    public event EventHandler? PopOutRequested;

    // Exchange (EWS) sends with the mailbox's primary address whatever is asked: its aliases are no choice.
    private static IEnumerable<MailIdentity> SendersOf(Account account, ServiceConnection connection) =>
        connection.ProviderId == Neruna.Core.Providers.ProviderIds.Ews ? account.Identities.Take(1) : account.Identities;

    /// <summary>The addresses of all mail accounts with their aliases; a choice only appears when there is more than one.</summary>
    public IReadOnlyList<SenderChoice> Senders { get; }

    public bool HasSenderChoice => Senders.Count > 1;

    private SenderChoice _sender;

    /// <summary>
    /// Who sends: an address of this or another account (a reply starts with the address it was sent to). Another
    /// account sends through its own server; the saved draft moves to its "Entwürfe", its signature replaces the one here.
    /// </summary>
    public SenderChoice Sender
    {
        get => _sender;
        set
        {
            if (value is null || value == _sender)
            {
                return;
            }

            var previous = _sender;
            _sender = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(From));
            OnPropertyChanged(nameof(FromText));
            OnPropertyChanged(nameof(FromAddress));
            MarkChanged();
            _ = RefreshSignAsync();
            if (value.Account.Id != previous.Account.Id)
            {
                _account = value.Account;
                _connection = value.Connection;
                OnPropertyChanged(nameof(Account));
                OnPropertyChanged(nameof(Connection));
                _ = SwitchAccountAsync(previous.Connection);
            }
        }
    }

    /// <summary>The sender's address and name.</summary>
    public MailIdentity From => _sender.Identity;

    // The draft saved so far lies in the other account's "Entwürfe": removed there, saved anew with this account.
    private async Task SwitchAccountAsync(ServiceConnection previous)
    {
        while (_saving)
        {
            await Task.Delay(50);
        }

        if (_draftRemoteId is { } id)
        {
            _draftRemoteId = null;
            try
            {
                await _mail.DeleteDraftAsync(previous, id);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Notice?.Invoke(this, T("Der Entwurf konnte nicht aus «Entwürfe» entfernt werden: ") + ex.Message);
            }
        }

        if (_editor is not null)
        {
            try
            {
                _signatureChosen = false;
                await PlaceSignatureAsync(await _signatures.ResolveAsync(_account.Id, _kind, ToAddresses()));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Notice?.Invoke(this, ex.Message);
            }
        }
    }

    private async Task RefreshSignAsync()
    {
        CanSign = (await SignCapabilitiesAsync()).CanSign;
        if (!CanSign)
        {
            Sign = false;
        }
    }

    public string FromText => From.ToString();

    /// <summary>The sender's address alone, for a narrow form (the full text is the tooltip).</summary>
    public string FromAddress => From.Email;

    public Account Account => _account;

    public ServiceConnection Connection => _connection;

    public bool IsWindow { get; }

    public bool CanPopOut => !IsWindow;

    public string WindowTitle => string.IsNullOrWhiteSpace(Subject) ? T("Neue E-Mail") : Subject;

    public ObservableCollection<ComposeAttachment> Attachments { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    public partial string To { get; set; }

    [ObservableProperty]
    public partial string Cc { get; set; }

    /// <summary>Blind copies: sent, but not shown to the other recipients (kept in the own sent copy and draft).</summary>
    [ObservableProperty]
    public partial string Bcc { get; set; } = string.Empty;

    /// <summary>Bcc only when wanted: shown by "Bcc" beside "An", or when the draft already has some.</summary>
    [ObservableProperty]
    public partial bool ShowBcc { get; set; }

    /// <summary>Cc like Bcc: shown on request ("Cc" beside "An"), or when the mail has some (e.g. "Allen antworten").</summary>
    [ObservableProperty]
    public partial bool ShowCc { get; set; }

    [RelayCommand]
    private void ShowCcField() => ShowCc = true;

    [RelayCommand]
    private void ShowBccField() => ShowBcc = true;


    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WindowTitle))]
    public partial string Subject { get; set; }

    [ObservableProperty]
    public partial string? Error { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    public partial bool IsSending { get; set; }

    /// <summary>S/MIME signature; only possible with an own valid certificate for the sender address.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEncrypt))]
    public partial bool Sign { get; set; }

    [ObservableProperty]
    public partial bool Encrypt { get; set; }

    /// <summary>An own S/MIME certificate for the sender exists – only then are Signieren and Verschlüsseln offered.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEncrypt))]
    public partial bool CanSign { get; set; }

    /// <summary>
    /// Verschlüsseln only together with Signieren: without an own certificate the copy in "Gesendet" could not be read
    /// (shown while switched on, so it can be switched off).
    /// </summary>
    public bool ShowEncrypt => Sign || Encrypt;

    // Signing off: encrypting goes off too; signing on again: encryption is checked again for the recipients.
    partial void OnSignChanged(bool value)
    {
        if (!value && Encrypt)
        {
            SetEncryptAutomatically(false);
        }
        else if (value)
        {
            ScheduleEncryptionCheck();
        }
    }

    /// <summary>Verschlüsseln is on, but a recipient has no certificate: shown beside "Senden"; sending asks.</summary>
    [ObservableProperty]
    public partial bool EncryptIncomplete { get; set; }

    /// <summary>Tooltip of "Verschlüsseln": why it was switched on or off automatically.</summary>
    [ObservableProperty]
    public partial string EncryptHint { get; set; } = T("Mit S/MIME verschlüsseln (Zertifikate aller Empfänger nötig)");

    public string SignHint => CanSign
        ? F("Digital signieren ({0})", MethodName)
        : T("Kein eigenes Zertifikat und kein PGP-Schlüssel für diese Adresse (Einstellungen → Zertifikate)");

    public string SignBadgeHint => F("Wird digital signiert ({0}) – unter «Mehr» abschaltbar", MethodName);

    // What the sender can sign with (the method chosen, or both checked to see whether there is a choice).
    private async Task<SecureMimeCapabilities> SignCapabilitiesAsync()
    {
        var smime = await _secureMime.GetCapabilitiesAsync(From.Email, [], SecureMethod.SMime);
        var pgp = await _secureMime.GetCapabilitiesAsync(From.Email, [], SecureMethod.Pgp);
        HasBothMethods = smime.CanSign && pgp is { CanSign: true, Method: SecureMethod.Pgp };
        var chosen = _methodChoice is null ? await _secureMime.GetCapabilitiesAsync(From.Email, []) : _methodChoice == SecureMethod.Pgp ? pgp : smime;
        Method = chosen.Method;
        return chosen;
    }

    /// <summary>The formatting toolbar, connected to the editor in <see cref="AttachEditorAsync"/>.</summary>
    public FormattingViewModel Formatting { get; }

    /// <summary>The text templates (own and the organisation's); none when composing without them (tests).</summary>
    public TextTemplateService? TextTemplates { get; init; }

    /// <summary>The "Textvorlage" menu: inserted at the caret, nothing replaced.</summary>
    public ObservableCollection<TextTemplateMenuItem> TemplateMenu { get; } = [];

    public bool HasTemplates => TemplateMenu.Count > 0;

    /// <summary>The "Signatur" menu: every signature plus "Keine Signatur".</summary>
    public ObservableCollection<SignatureMenuItem> SignatureMenu { get; } = [];

    partial void OnCanSignChanged(bool value) => OnPropertyChanged(nameof(SignHint));

    // Once the user switches encryption themselves, recipients no longer change it.
    partial void OnEncryptChanged(bool value)
    {
        if (!value)
        {
            EncryptIncomplete = false;
        }

        OnPropertyChanged(nameof(ShowEncrypt));
        if (!_settingEncrypt)
        {
            _encryptChosen = true;
            ScheduleEncryptionCheck(); // the hint names recipients without a certificate
        }
    }

    partial void OnToChanged(string value)
    {
        ScheduleEncryptionCheck();
        RefreshTemplateRecipient();
        _ = FollowRecipientSignatureAsync();
    }

    /// <summary>The addresses in «An», as far as they can be read yet.</summary>
    private List<string> ToAddresses() =>
        InternetAddressList.TryParse(To ?? string.Empty, out var list) ? [.. list.Mailboxes.Select(m => m.Address)] : [];

    /// <summary>
    /// «An» changed: the signature last used for these recipients (e.g. «Du»), as long as the user has not picked one
    /// in this mail.
    /// </summary>
    private async Task FollowRecipientSignatureAsync()
    {
        if (_editor is null || _signatureChosen || !_signatureKnown)
        {
            return;
        }

        var version = ++_signatureVersion;
        try
        {
            var signature = await _signatures.ResolveAsync(_account.Id, _kind, ToAddresses());
            if (version == _signatureVersion && !_signatureChosen && signature?.Id != _signature?.Id)
            {
                await PlaceSignatureAsync(signature);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Notice?.Invoke(this, ex.Message);
        }
    }

    /// <summary>Puts <paramref name="signature"/> in its place in the text (automatically; not the user's choice).</summary>
    private Task PlaceSignatureAsync(Signature? signature)
    {
        _signature = signature;
        _signatureKnown = true;
        return Formatting.RunAsync($"neruna.setSignature({FormattingViewModel.Js(signature?.Html ?? string.Empty)})");
    }

    partial void OnCcChanged(string value)
    {
        ShowCc |= !string.IsNullOrWhiteSpace(value); // e.g. added by the contact picker
        ScheduleEncryptionCheck();
    }

    partial void OnBccChanged(string value)
    {
        ShowBcc |= !string.IsNullOrWhiteSpace(value);
        ScheduleEncryptionCheck();
    }

    private void ScheduleEncryptionCheck()
    {
        IsAskingUnencrypted = false; // the question was about the recipients as they were
        if (!_initialized)
        {
            return;
        }

        // Checked shortly after typing stops; an older check never overwrites a newer one.
        var version = ++_recipientVersion;
        _ = CheckLaterAsync();

        async Task CheckLaterAsync()
        {
            await Task.Delay(400);
            await UpdateEncryptionAsync(version);
        }
    }

    private async Task UpdateEncryptionAsync(int version)
    {
        if (version != _recipientVersion)
        {
            return;
        }

        // Switched on by hand (or a reply to encrypted mail): recipients do not switch it off, but the hint says who
        // has no certificate – sending then asks (see SendAsync).
        if (!_autoEncrypt || _encryptChosen)
        {
            await UpdateChosenEncryptionHintAsync(version);
            return;
        }

        if (!Sign)
        {
            SetEncryptAutomatically(false);
            return;
        }

        var recipients = new[] { To, Cc, Bcc }
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .SelectMany(text => InternetAddressList.TryParse(text, out var list) ? list.Mailboxes.Select(m => m.Address) : [])
            .ToList();
        if (recipients.Count == 0)
        {
            SetEncryptAutomatically(false);
            EncryptHint = T("Wird automatisch eingeschaltet, sobald für alle Empfänger ein Zertifikat bekannt ist");
            return;
        }

        // The sender is always encrypted to as well (readable copy in "Gesendet").
        var sender = From.Email;
        var capabilities = await _secureMime.GetCapabilitiesAsync(sender, recipients.Append(sender), _methodChoice);
        if (version != _recipientVersion || _encryptChosen)
        {
            return;
        }

        Method = capabilities.Method;
        var missing = capabilities.RecipientsWithoutCertificate;
        SetEncryptAutomatically(missing.Count == 0);
        EncryptHint = missing.Count == 0
            ? ByMethod(T("Automatisch verschlüsselt: Zertifikate aller Empfänger sind bekannt"), T("Automatisch verschlüsselt (PGP): Schlüssel aller Empfänger sind bekannt"))
            : ByMethod(T("Nicht automatisch verschlüsselt – kein Zertifikat für: "), T("Nicht automatisch verschlüsselt – kein PGP-Schlüssel für: ")) + string.Join(", ", missing);
    }

    private async Task UpdateChosenEncryptionHintAsync(int version)
    {
        if (!Encrypt)
        {
            EncryptIncomplete = false;
            EncryptHint = ByMethod(T("Mit S/MIME verschlüsseln (Zertifikate aller Empfänger nötig)"), T("Mit PGP verschlüsseln (Schlüssel aller Empfänger nötig)"));
            return;
        }

        // Switched on by hand: the keys still missing are looked up online, once per address.
        var missing = await MissingCertificatesAsync();
        if (version == _recipientVersion && Encrypt && await LookUpKeysAsync(missing))
        {
            missing = await MissingCertificatesAsync();
        }

        if (version == _recipientVersion && Encrypt)
        {
            EncryptIncomplete = missing.Count > 0;
            EncryptHint = missing.Count == 0
                ? ByMethod(T("Verschlüsselt: Zertifikate aller Empfänger sind bekannt"), T("Verschlüsselt (PGP): Schlüssel aller Empfänger sind bekannt"))
                : ByMethod(T("Kein Zertifikat für: "), T("Kein PGP-Schlüssel für: ")) + string.Join(", ", missing) + T(" – beim Senden wird nachgefragt");
        }
    }

    // Looks up the PGP keys of these recipients online (each address once per mail); true if one was found.
    private async Task<bool> LookUpKeysAsync(IReadOnlyList<string> missing)
    {
        var ask = missing.Where(_keysLookedUp.Add).ToList();
        if (ask.Count == 0)
        {
            return false;
        }

        try
        {
            return (await _secureMime.FindPgpKeysAsync(ask)).Count > 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Notice?.Invoke(this, ex.Message);
            return false;
        }
    }

    // The recipients without a known certificate (the sender is encrypted to as well, for "Gesendet").
    private async Task<IReadOnlyList<string>> MissingCertificatesAsync()
    {
        var recipients = RecipientAddresses.ToList();
        if (recipients.Count == 0)
        {
            return [];
        }

        var capabilities = await _secureMime.GetCapabilitiesAsync(From.Email, recipients.Append(From.Email), _methodChoice);
        Method = capabilities.Method;
        return capabilities.RecipientsWithoutCertificate;
    }

    /// <summary>
    /// Sending encrypted while a recipient has no certificate: the bar asks whether to send unencrypted or to change the
    /// recipients (encryption is never dropped silently).
    /// </summary>
    [ObservableProperty]
    public partial bool IsAskingUnencrypted { get; set; }

    [ObservableProperty]
    public partial string UnencryptedQuestion { get; set; } = string.Empty;

    [RelayCommand]
    private async Task SendUnencryptedAsync()
    {
        IsAskingUnencrypted = false;
        Encrypt = false;
        await SendAsync();
    }

    [RelayCommand]
    private void KeepEncrypted() => IsAskingUnencrypted = false;

    private void SetEncryptAutomatically(bool value)
    {
        _settingEncrypt = true;
        try
        {
            Encrypt = value;
        }
        finally
        {
            _settingEncrypt = false;
        }
    }

    /// <summary>
    /// Signs automatically when the sender has a certificate, and encrypts automatically while certificates of all
    /// recipients are known (both can be switched off in the settings). A popped-out draft keeps its own choice.
    /// </summary>
    public async Task InitializeAsync(bool? sign = null, bool? encrypt = null)
    {
        CanSign = (await SignCapabilitiesAsync()).CanSign;
        Sign = CanSign && (sign ?? await _settings.GetBoolAsync(SettingKeys.AutoSign, fallback: true));

        // Replies to encrypted mail stay encrypted; otherwise the recipients decide.
        _encryptChosen = encrypt is not null || Encrypt;
        SetEncryptAutomatically(encrypt ?? Encrypt);
        _autoEncrypt = await _settings.GetBoolAsync(SettingKeys.AutoEncrypt, fallback: true);
        _initialized = true;
        await UpdateEncryptionAsync(_recipientVersion);
        foreach (var signature in await _signatures.GetAllAsync())
        {
            SignatureMenu.Add(new SignatureMenuItem(signature.Name, signature, ChooseSignatureCommand));
        }

        SignatureMenu.Add(new SignatureMenuItem(T("Keine Signatur"), null, ChooseSignatureCommand));
    }

    public ComposeKind Kind => _kind;

    /// <summary>Called by the view once its editor exists; loads the draft (with signature) in the user's default font.</summary>
    public async Task AttachEditorAsync(IHtmlEditor editor)
    {
        ArgumentNullException.ThrowIfNull(editor);
        _editor = editor;
        if (_wired.Add(editor)) // the same editor again after Park: wired already
        {
            editor.SendRequested += (_, _) =>
            {
                if (SendCommand.CanExecute(null))
                {
                    _ = SendCommand.ExecuteAsync(null);
                }
            };
            editor.SaveRequested += (_, _) => _ = SaveDraftCommand.ExecuteAsync(null);
            editor.ContentChanged += (_, _) =>
            {
                MarkChanged();
                ScheduleReminderCheck();
            };
        }

        var font = await _settings.GetAsync(SettingKeys.ComposeFont) is { Length: > 0 } configured ? configured : FontCatalog.DefaultFont;
        var size = double.TryParse(await _settings.GetAsync(SettingKeys.ComposeFontSize), NumberStyles.Float, CultureInfo.InvariantCulture, out var pt) ? pt : 11;

        // A popped-out or saved draft already carries its signature (which one is not known: left as it is). Otherwise
        // the one last used for these recipients, else the account's default.
        ComposeDraft draft;
        if (_parked || _draft.HtmlBody?.Contains(SignatureBlock.ElementId, StringComparison.Ordinal) == true || _draft.DraftRemoteId is not null)
        {
            draft = _draft;
        }
        else
        {
            _signature = await _signatures.ResolveAsync(_account.Id, _kind, ToAddresses());
            _signatureKnown = true;
            draft = SignatureBlock.Apply(_draft, _signature);
        }

        var html = draft.HtmlBody ?? (string.IsNullOrEmpty(draft.Body) ? string.Empty : PlainToHtml(draft.Body));
        Formatting.Attach(editor, html, font, size, T("Nachricht verfassen …"));
        editor.SetAutoLists(await _settings.GetBoolAsync(SettingKeys.ComposeAutoLists, fallback: true));
        editor.SetParagraphSpacing(await _settings.GetParagraphSpacingAsync());
        _editorDraft = draft;
        ScheduleReminderCheck(); // a draft opened again may already announce an attachment
        await LoadTemplatesAsync(editor);
    }

    /// <summary>
    /// The form leaves the screen (switching to the calendar): the text typed so far stays with it for when it comes
    /// back in a new editor, and the draft is saved.
    /// </summary>
    public void Park(IHtmlEditor editor)
    {
        if (_finished || editor != _editor)
        {
            return;
        }

        var shown = _editorDraft ?? _draft;
        _draft = editor.IsPlainText ? shown with { HtmlBody = null, Body = editor.GetPlainText() }
            : editor.LastHtml is { } html ? shown with { HtmlBody = html }
            : shown;
        _editor = null;
        _editorDraft = null;
        _parked = true;
        if (IsDirty)
        {
            _ = SaveDraftCommand.ExecuteAsync(null);
        }
    }

    /// <summary>
    /// Everything typed so far, to continue in another window. This form is finished afterwards: the window takes over
    /// the draft (and its saved copy).
    /// </summary>
    public async Task<(ComposeDraft Draft, bool Sign, bool Encrypt)> CaptureAsync()
    {
        Finish();
        while (_saving)
        {
            await Task.Delay(50);
        }

        // A copy on this device goes over to the window with the draft.
        var draft = await SnapshotAsync();
        if (_hasLocalCopy && _localKey is { } key && draft.DraftRemoteId is null)
        {
            draft = draft with { DraftRemoteId = LocalDraftStore.RemoteIdOf(key) };
        }
        else if (!LocalDraftStore.IsLocal(draft.DraftRemoteId))
        {
            // The window goes on with the version on the server and saves its own copy within moments; this one left
            // behind would be stored a second time by the next sync.
            RemoveLocalCopy();
        }

        ReleaseLocalCopy();
        return (draft, Sign, Encrypt);
    }

    // The current state as a draft: recipients, subject, text (HTML or plain), attachments, identity of the saved copy.
    private async Task<ComposeDraft> SnapshotAsync()
    {
        string? html = null;
        var body = string.Empty;
        if (_editor is { IsPlainText: true })
        {
            body = _editor.GetPlainText();
        }
        else
        {
            // Before the editor has loaded, the prepared content is still what the user sees.
            html = (_editor is null ? null : await _editor.GetHtmlAsync()) ?? (_editorDraft ?? _draft).HtmlBody;
            body = html is null ? (_editorDraft ?? _draft).Body : string.Empty;
        }

        return _draft with
        {
            From = From.Email,
            To = To,
            Cc = Cc,
            Bcc = Bcc,
            Subject = Subject,
            HtmlBody = html,
            Body = body,
            Attachments = Attachments.Select(a => a.Entity).ToList(),
            DraftRemoteId = _draftRemoteId,
            MessageId = _messageId,
        };
    }

    [RelayCommand]
    private Task SaveDraftAsync() => SaveDraftCoreAsync();

    private async Task SaveDraftCoreAsync()
    {
        if (_saving || _finished)
        {
            return;
        }

        _saving = true;
        try
        {
            var version = _changes;
            await StoreDraftAsync(await SnapshotAsync(), version);
            DraftStatus = F("Entwurf gespeichert um {0:t}", DateTime.Now);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DraftStatus = (_hasLocalCopy ? T("Entwurf nur auf diesem Gerät gesichert: ") : T("Entwurf nicht gespeichert: ")) + ex.Message;
        }
        finally
        {
            _saving = false;
        }
    }

    // Drafts are stored as plain MIME without S/MIME; signing and encryption happen only when sending.
    private async Task StoreDraftAsync(ComposeDraft draft, int version)
    {
        var message = MessageComposer.Build(SenderAddress, draft, [], forDraft: true);
        await KeepLocalCopyAsync(message);
        try
        {
            _draftRemoteId = await _mail.SaveDraftAsync(_connection, message, _draftRemoteId);
        }
        catch (NotSupportedException)
        {
            RemoveLocalCopy(); // this account has no "Entwürfe": the copy could never get there
            throw;
        }

        RemoveLocalCopy(); // the server has it now
        _savedChanges = version;
        DraftChanged?.Invoke(this, EventArgs.Empty);
    }

    // The safety copy on this device (LocalDraftStore): written before every save to "Entwürfe", so a draft survives a
    // lost connection or Neruna ending unexpectedly; the account's next sync puts a copy left behind into "Entwürfe".
    private string? _localKey;
    private bool _hasLocalCopy;

    private async Task KeepLocalCopyAsync(MimeMessage message)
    {
        if (_mail.LocalDrafts is not { } local)
        {
            return;
        }

        try
        {
            _localKey ??= local.Begin(_connection.Id);
            await local.SaveAsync(_localKey, message);
            _hasLocalCopy = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _hasLocalCopy = false; // disk full or not writable: "Entwürfe" on the server is still tried
        }
    }

    private void RemoveLocalCopy()
    {
        if (_localKey is { } key && _hasLocalCopy)
        {
            _mail.LocalDrafts?.Remove(key);
            _hasLocalCopy = false;
        }
    }

    // The form is gone: a copy still on this device is from now on the sync's to put into "Entwürfe".
    private void ReleaseLocalCopy()
    {
        if (_localKey is { } key)
        {
            _mail.LocalDrafts?.End(key);
            _localKey = null;
        }
    }

    /// <summary>
    /// The form is going away (another message opened, window closed): takes the text right away – the editor may be
    /// gone a moment later – and stores it in "Entwürfe" in the background, if anything changed.
    /// </summary>
    public async Task SaveOnLeaveAsync()
    {
        if (_finished)
        {
            return;
        }

        Finish();
        if (!IsDirty)
        {
            return;
        }

        var version = _changes;
        var draft = await SnapshotAsync();
        _ = StoreInBackgroundAsync(draft, version);
    }

    private async Task StoreInBackgroundAsync(ComposeDraft draft, int version)
    {
        while (_saving)
        {
            await Task.Delay(100);
        }

        try
        {
            await StoreDraftAsync(draft, version);
            Notice?.Invoke(this, T("Entwurf gespeichert (Ordner «Entwürfe»)."));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Notice?.Invoke(this, _hasLocalCopy
                ? T("Entwurf auf diesem Gerät gesichert. Er kommt in «Entwürfe», sobald das Konto wieder erreichbar ist.")
                : T("Entwurf konnte nicht gespeichert werden: ") + ex.Message);
        }
        finally
        {
            var waiting = _hasLocalCopy;
            ReleaseLocalCopy();
            if (waiting)
            {
                DraftChanged?.Invoke(this, EventArgs.Empty); // "Entwürfe" shows the copy on this device
            }
        }
    }

    /// <summary>
    /// Closing Neruna with this draft open, "Speichern": stores it now and waits until it is on the server.
    /// </summary>
    /// <returns>False if it could not be stored (the reason is in <see cref="Error"/>).</returns>
    public async Task<bool> SaveBeforeExitAsync()
    {
        if (_finished)
        {
            return true;
        }

        Finish();
        while (_saving)
        {
            await Task.Delay(50);
        }

        if (!IsDirty)
        {
            return true;
        }

        try
        {
            await StoreDraftAsync(await SnapshotAsync(), _changes);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_hasLocalCopy)
            {
                return true; // safe on this device; the next start puts it into "Entwürfe"
            }

            Error = T("Entwurf nicht gespeichert: ") + ex.Message;
            _finished = false;
            return false;
        }
    }

    /// <summary>Closing Neruna with this draft open, "Nicht speichern": the latest changes are dropped.</summary>
    public void DiscardOnExit() => Finish();

    /// <summary>"Offerte Netzwerk" or "(ohne Betreff)" for the question on closing.</summary>
    public string Title => string.IsNullOrWhiteSpace(Subject) ? T("(ohne Betreff)") : Subject.Trim();

    private void Finish()
    {
        _finished = true;
        _autosave.Stop();
        _reminderTimer?.Stop();
    }

    // Once sent or discarded, the saved copy in "Entwürfe" is not needed any more.
    private async Task RemoveSavedDraftAsync()
    {
        while (_saving)
        {
            await Task.Delay(50);
        }

        RemoveLocalCopy();
        ReleaseLocalCopy();
        if (_draftRemoteId is not { } id)
        {
            return;
        }

        try
        {
            await _mail.DeleteDraftAsync(_connection, id);
            _draftRemoteId = null;
            DraftChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Notice?.Invoke(this, T("Der Entwurf konnte nicht aus «Entwürfe» entfernt werden: ") + ex.Message);
        }
    }

    private MailboxAddress SenderAddress =>
        new(From.DisplayName, string.IsNullOrEmpty(From.Email) ? throw new InvalidOperationException("Account has no email address.") : From.Email);

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task SendAsync()
    {
        Error = null;
        if (!InternetAddressList.TryParse(To, out _) || (Cc.Trim().Length > 0 && !InternetAddressList.TryParse(Cc, out _))
            || (Bcc.Trim().Length > 0 && !InternetAddressList.TryParse(Bcc, out _)))
        {
            Error = T("Bitte gültige Empfängeradressen eingeben (mehrere mit Komma trennen).");
            return;
        }

        if (!await MaySendWithoutSubjectAsync() || !await MaySendWithoutAttachmentAsync())
        {
            return;
        }

        if (Encrypt && await MissingCertificatesAsync() is { Count: > 0 } lacking && (!await LookUpKeysAsync(lacking) || await MissingCertificatesAsync() is { Count: > 0 }))
        {
            var missing = await MissingCertificatesAsync();
            UnencryptedQuestion = ByMethod(
                F("Für {0} ist kein Zertifikat bekannt – verschlüsselt kann diese E-Mail so nicht gesendet werden.", string.Join(", ", missing)),
                F("Für {0} ist kein PGP-Schlüssel bekannt – verschlüsselt kann diese E-Mail so nicht gesendet werden.", string.Join(", ", missing)));
            IsAskingUnencrypted = true;
            return;
        }

        IsAskingUnencrypted = false;
        IsSending = true;
        try
        {
            if (!await ProtectPdfsForSendingAsync())
            {
                return;
            }

            var message = MessageComposer.Build(SenderAddress, await SnapshotAsync(), []);
            Receipts.Request(message, RequestDeliveryReceipt, RequestReadReceipt);
            await _secureMime.ProtectAsync(message, Sign, Encrypt, _methodChoice);
            await _mail.SendAsync(_connection, message);
            Sent?.Invoke(this, message);
            await RememberSignatureAsync();
            if (AfterSent is { } afterSent)
            {
                await afterSent();
            }

            Finish();
            await RemoveSavedDraftAsync();
            Closed?.Invoke(this, true);
        }
        catch (SecureMimeException ex)
        {
            Error = ex.Message + (Encrypt ? T(" – ohne Verschlüsselung senden: Schalter «Verschlüsseln» ausschalten.") : string.Empty);
        }
        catch (Exception ex)
        {
            Error = T("Senden fehlgeschlagen: ") + ex.Message;
        }
        finally
        {
            IsSending = false;
        }
    }

    private bool CanSend() => !IsSending && !string.IsNullOrWhiteSpace(To);

    // Sent: the next mail to these recipients gets the same signature (only a deviation from the default is kept).
    private async Task RememberSignatureAsync()
    {
        if (!_signatureKnown)
        {
            return;
        }

        try
        {
            await _signatures.RememberAsync(_account.Id, _kind, ToAddresses(), _signature);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The mail is sent; only the choice is not kept.
            Notice?.Invoke(this, ex.Message);
        }
    }

    [RelayCommand]
    private async Task AddAttachmentAsync() => await AttachFilesAsync(await _files.PickFilesAsync(T("Datei anhängen")));

    /// <summary>Files as attachments (picked, or dragged into the mail); folders cannot be attached.</summary>
    public async Task AttachFilesAsync(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        foreach (var path in paths)
        {
            if (Directory.Exists(path))
            {
                Error = F("«{0}» ist ein Ordner – Ordner lassen sich nur als Link einfügen (beim Ziehen Ctrl drücken).", Path.GetFileName(path.TrimEnd('/', '\\')));
                continue;
            }

            try
            {
                var entity = await new BodyBuilder().Attachments.AddAsync(path);
                Attachments.Add(new ComposeAttachment(Path.GetFileName(path), entity));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Error = F("«{0}» konnte nicht gelesen werden: {1}", Path.GetFileName(path), ex.Message);
            }
        }
    }

    /// <summary>A dropped file known only by its content (no path): attached as is.</summary>
    public void AttachData(string name, byte[]? data, bool tooLarge)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (data is null)
        {
            Error = tooLarge ? F("«{0}» ist zu gross zum Hineinziehen – bitte über «Anhängen» wählen.", name) : F("«{0}» konnte nicht gelesen werden.", name);
            return;
        }

        var entity = new BodyBuilder().Attachments.Add(name, data);
        Attachments.Add(new ComposeAttachment(name, entity));
    }

    /// <summary>Messages dragged in from the mail list: attached as .eml, as with "Als Anhang weiterleiten".</summary>
    public async Task AttachMessagesAsync(Func<Task<IReadOnlyList<MimeMessage>>> load)
    {
        ArgumentNullException.ThrowIfNull(load);
        IReadOnlyList<MimeMessage> messages;
        try
        {
            messages = await load();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Error = T("Nachrichten konnten nicht geladen werden") + ": " + ex.Message;
            return;
        }

        foreach (var message in messages)
        {
            var part = new MessagePart { Message = message, ContentDisposition = new ContentDisposition(ContentDisposition.Attachment) };
            part.ContentDisposition.FileName = MessageContent.FileNameOf(part);
            Attachments.Add(new ComposeAttachment(part.ContentDisposition.FileName, part));
        }

        if (messages.Count > 0)
        {
            MarkChanged();
        }
    }

    /// <summary>
    /// Links to the files where they were dropped: the path as text, so it reads the same in every mail program
    /// (in Neruna it is only clickable for recipients who set the sender as safe).
    /// </summary>
    public async Task InsertFileLinksAsync(IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (_editor is null || paths.Count == 0)
        {
            return;
        }

        var html = string.Join("<br>", paths.Select(p => $"<a href=\"{System.Net.WebUtility.HtmlEncode(FileLinks.ToUri(p))}\">{System.Net.WebUtility.HtmlEncode(p)}</a>"));
        var text = string.Join(Environment.NewLine, paths.Select(p => "<" + FileLinks.ToUri(p) + ">"));
        await _editor.InsertAtDropAsync(html, text);
        MarkChanged();
    }

    [RelayCommand]
    private void RemoveAttachment(ComposeAttachment attachment) => Attachments.Remove(attachment);

    [RelayCommand]
    private async Task DiscardAsync()
    {
        // Asks only when something would be lost: typed text or a draft saved in "Entwürfe" or on this device. Saving
        // stops while asking, so the draft cannot come back by autosave after it was discarded.
        if (IsDirty || _draftRemoteId is not null || _hasLocalCopy)
        {
            _autosave.Stop();
            if (!await AskDiscardAsync(T("Entwurf verwerfen?"), T("Der Text und der gespeicherte Entwurf werden gelöscht."), T("Verwerfen")))
            {
                if (!_finished)
                {
                    _autosave.Start();
                }

                return;
            }
        }

        Finish();
        await RemoveSavedDraftAsync();
        Closed?.Invoke(this, false);
    }

    /// <summary>Where the caret goes when the editor opens (-1: the usual place); "Loslösen" carries it over.</summary>
    public int StartCaret { get; set; } = -1;

    /// <summary>The caret in the text now, -1 without one.</summary>
    public Task<int> CaretAsync() => _editor?.GetCaretAsync() ?? Task.FromResult(-1);

    /// <summary>The question before discarding (replaceable in tests, where no window can ask).</summary>
    internal Func<string, string, string, Task<bool>> AskDiscardAsync { get; set; } = Neruna.Desktop.Infrastructure.DeleteConfirmation.AskAlwaysAsync;

    /// <summary>Asks before sending without a subject (true: send anyway); replaced in the snapshot tool.</summary>
    internal Func<Task<bool>> ConfirmSendWithoutSubject { get; set; } = () =>
        Views.ChoiceDialog.ShowInFrontAsync(T("Ohne Betreff senden?"),
            T("Diese E-Mail hat keinen Betreff. Ein Betreff hilft den Empfängern, die Nachricht einzuordnen und wiederzufinden."),
            (T("Ohne Betreff senden"), true, false), (T("Betreff eingeben"), false, true));

    /// <summary>"Betreff eingeben": the view puts the cursor into the subject field.</summary>
    public event EventHandler? SubjectRequested;

    private bool _sendWithoutSubject;

    // An empty subject asks once; "Ohne Betreff senden" is not asked again for this mail (e.g. after another question).
    private async Task<bool> MaySendWithoutSubjectAsync()
    {
        if (!string.IsNullOrWhiteSpace(Subject) || _sendWithoutSubject)
        {
            return true;
        }

        if (await ConfirmSendWithoutSubject())
        {
            _sendWithoutSubject = true;
            return true;
        }

        SubjectRequested?.Invoke(this, EventArgs.Empty);
        return false;
    }

    [RelayCommand]
    private void PopOut() => PopOutRequested?.Invoke(this, EventArgs.Empty);

    // Menu and "kürzel::" shortcuts of the text templates.
    private async Task LoadTemplatesAsync(IHtmlEditor editor)
    {
        if (TextTemplates is null)
        {
            return;
        }

        TemplateMenu.Clear();
        foreach (var template in await TextTemplates.GetAllAsync())
        {
            var title = template.Shortcut is { } key ? $"{template.Name}   ({key}::)" : template.Name;
            TemplateMenu.Add(new TextTemplateMenuItem(title, template, InsertTemplateCommand));
        }

        OnPropertyChanged(nameof(HasTemplates));
        _shortcutTemplates = await TextTemplates.GetShortcutsAsync();
        await PushShortcutsAsync(editor);
    }

    private IReadOnlyDictionary<string, TextTemplate> _shortcutTemplates = new Dictionary<string, TextTemplate>();
    private int _shortcutVersion;

    // The editor replaces "kürzel::" itself, so it gets the templates already filled for the current recipient – again
    // whenever "An" changes (see OnToChanged).
    private async Task PushShortcutsAsync(IHtmlEditor editor)
    {
        var recipient = _shortcutTemplates.Values.Any(t => TemplateFields.HasFields(t.Html)) ? await TemplateRecipientAsync() : null;
        editor.SetShortcuts(_shortcutTemplates.ToDictionary(
            p => p.Key, p => FilledTemplate(p.Value, recipient), StringComparer.OrdinalIgnoreCase));
    }

    private static (string Html, string Text) FilledTemplate(TextTemplate template, TemplateRecipient? recipient)
    {
        var html = TemplateFields.Fill(template.Html, recipient);
        return (html, HtmlText.ToPlainText(html));
    }

    /// <summary>Who {{recipient_…}} in text templates stands for: the first address in "An", with its contact.</summary>
    private Task<TemplateRecipient?> TemplateRecipientAsync() =>
        TemplateFields.ResolveAsync(To, email => Recipients?.FindContactAsync(email) ?? Task.FromResult<Neruna.Core.Contacts.ContactCard?>(null));

    private void RefreshTemplateRecipient()
    {
        if (_editor is not { } editor || !_shortcutTemplates.Values.Any(t => TemplateFields.HasFields(t.Html)))
        {
            return;
        }

        _ = RefreshLaterAsync(editor, ++_shortcutVersion);
    }

    // Once typing in "An" pauses; a later change wins.
    private async Task RefreshLaterAsync(IHtmlEditor editor, int version)
    {
        await Task.Delay(400);
        if (version == _shortcutVersion)
        {
            await PushShortcutsAsync(editor);
        }
    }

    [RelayCommand]
    private async Task InsertTemplate(TextTemplate? template)
    {
        if (template is null || _editor is null)
        {
            return;
        }

        MarkChanged();
        var (html, text) = FilledTemplate(template, TemplateFields.HasFields(template.Html) ? await TemplateRecipientAsync() : null);
        await _editor.InsertAsync(html, text);
    }

    /// <summary>Picked in the menu: stays, whatever the recipients – and is remembered for them when sending.</summary>
    [RelayCommand]
    private Task ChooseSignature(Signature? signature)
    {
        MarkChanged();
        _signatureChosen = true;
        return PlaceSignatureAsync(signature);
    }

    private static string PlainToHtml(string text) =>
        string.Join("", text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Select(line => "<div>" + (line.Length == 0 ? "<br>" : WebUtility.HtmlEncode(line)) + "</div>"));
}

/// <summary>An attachment of the mail being written; PDFs know whether they need a password to open.</summary>
internal sealed partial class ComposeAttachment(string fileName, MimeEntity entity) : ObservableObject
{
    public string FileName { get; } = fileName;

    public MimeEntity Entity { get; } = entity;

    public bool IsPdf { get; } = fileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) || entity.ContentType.IsMimeType("application", "pdf");

    /// <summary>Opens only with a password (checked when attached).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanProtect))]
    public partial bool IsProtected { get; set; }

    /// <summary>Settings → PDF: "Mit Kennwort schützen" is offered (on unless switched off).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanProtect))]
    public partial bool OffersProtection { get; set; }

    public bool CanProtect => OffersProtection && IsPdf && !IsProtected;

    /// <summary>Whether <see cref="IsProtected"/> was looked up already.</summary>
    public bool IsChecked { get; set; }
}

/// <summary>An address to send from: of which account (through its server), with which name.</summary>
internal sealed class SenderChoice(Account account, ServiceConnection connection, MailIdentity identity)
{
    public Account Account { get; } = account;

    public ServiceConnection Connection { get; } = connection;

    public MailIdentity Identity { get; } = identity;

    /// <summary>With several accounts, the account's name too where the address alone does not say it.</summary>
    public bool ShowAccount { get; set; }

    public override string ToString() => ShowAccount ? $"{Identity} – {Account.Title}" : Identity.ToString();
}

/// <summary>One language in "Mehr → Rechtschreibsprache".</summary>
internal sealed partial class SpellLanguageMenuItem(SpellLanguage language, System.Windows.Input.ICommand command) : ObservableObject
{
    public SpellLanguage Language { get; } = language;

    public string Title => Language.Name;

    public System.Windows.Input.ICommand Command { get; } = command;

    [ObservableProperty]
    public partial bool IsChecked { get; set; }
}

internal sealed record SignatureMenuItem(string Title, Signature? Signature, System.Windows.Input.ICommand Command);

internal sealed record TextTemplateMenuItem(string Title, TextTemplate Template, System.Windows.Input.ICommand Command);

/// <summary>The recipient fields of the compose form.</summary>
internal enum RecipientField
{
    To,
    Cc,
    Bcc,
}
