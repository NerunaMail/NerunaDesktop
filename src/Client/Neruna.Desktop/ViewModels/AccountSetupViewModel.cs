using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Neruna.Contracts.Discovery;
using Neruna.Core.Accounts;
using Neruna.Core.Discovery;
using Neruna.Core.Security;
using Neruna.Desktop.Infrastructure;
using Neruna.Providers.Dav;
using Neruna.Providers.Ews;
using Neruna.Providers.Imap;
using static Neruna.Core.Localization.Texts;

namespace Neruna.Desktop.ViewModels;

/// <summary>
/// "Konto hinzufügen": the address first – Neruna tells the provider (Microsoft, Google, Proton: their own way) or
/// looks up the servers; "Manuell einrichten" offers the kinds of account. Then password → verify → save.
/// The account is assembled through <see cref="AccountSetupService"/>, so every registered provider
/// takes what it understands from the configuration (IMAP/SMTP, CalDAV, CardDAV).
/// Leaving the IMAP server empty creates a calendar/contacts-only account.
/// </summary>
internal sealed partial class AccountSetupViewModel(AccountDiscovery discovery, AccountSetupService setup, HttpClient davProbeClient) : ViewModelBase
{
    /// <summary>Set by the shell: TLS client certificates (Exchange behind a reverse proxy); without it none can be chosen.</summary>
    public ClientCertificates? Certificates { get; init; }

    /// <summary>Set by the shell: where the user's own Antwortadresse of an account is kept.</summary>
    public Neruna.Core.ISettingsStore? Settings { get; init; }

    /// <summary>"Antwortadresse (Reply-To)": answers to mail from this account go there, e.g. sent as info@, answered to the own address.</summary>
    [ObservableProperty]
    public partial string ReplyTo { get; set; } = string.Empty;

    /// <summary>Set by the organisation in Neruna Cloud: shown, not changeable here.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditReplyTo))]
    public partial bool IsReplyToFromCloud { get; set; }

    public bool CanEditReplyTo => !IsReplyToFromCloud;

    private async Task LoadReplyToAsync(Account account)
    {
        var (address, fromCloud) = await Neruna.Core.Mail.ReplyAddress.GetAsync(Settings, account);
        ReplyTo = address ?? string.Empty;
        IsReplyToFromCloud = fromCloud;
        if (ReplyTo.Length > 0)
        {
            ShowAdvanced = true;
        }
    }

    /// <summary>The user's own Antwortadresse (not when the organisation set one).</summary>
    /// <returns>False with <see cref="Error"/> set when it is no valid address.</returns>
    private bool CheckReplyTo()
    {
        if (IsReplyToFromCloud || Neruna.Core.Mail.ReplyAddress.IsValid(ReplyTo))
        {
            return true;
        }

        Error = F("«{0}» ist keine gültige E-Mail-Adresse.", ReplyTo.Trim());
        ShowAdvanced = true;
        return false;
    }

    private async Task SaveReplyToAsync(Guid accountId)
    {
        if (!IsReplyToFromCloud && Settings is not null)
        {
            await Neruna.Core.Mail.ReplyAddress.SetAsync(Settings, accountId, ReplyTo);
        }
    }

    /// <summary>Set by the shell: picks a certificate file.</summary>
    public IFileService? Files { get; init; }

    // ── Step 1 for a new account: the address (the provider is told from it), or "Manuell einrichten": which kind.
    //    Everything with IMAP/CalDAV/CardDAV is one kind (found automatically); only providers with their own sign-in are separate. ──

    /// <summary>"address", "choose", "mailserver", "imap", "exchange", "proton", "nextcloud", "dav", "microsoft" or "google".</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAddressStep), nameof(IsChoosing), nameof(IsMailServerStep), nameof(IsImap), nameof(IsExchange), nameof(IsProton), nameof(IsNextcloud), nameof(IsDav), nameof(IsMailForm), nameof(IsMicrosoft), nameof(IsGoogle), nameof(IsSignInStep), nameof(SignInText), nameof(SignInNote), nameof(ShowGoogleTesting), nameof(CanGoBack),
        nameof(Subtitle), nameof(NeedsPassword), nameof(PasswordLabel))]
    [NotifyCanExecuteChangedFor(nameof(CreateCommand), nameof(SaveDavCommand))]
    public partial string Step { get; set; } = "address";

    /// <summary>A new account starts here: only the address, and the ways around it (Neruna Cloud, manual setup).</summary>
    public bool IsAddressStep => Step == "address";

    public bool IsChoosing => Step == "choose";

    /// <summary>Reached through "Manuell einrichten": "Zurück" leads to the kinds again, not to the address.</summary>
    private bool _viaChoice;

    /// <summary>"Erweiterte Optionen" (Antwortadresse, aliases, any certificate): folded unless one of them is in use.</summary>
    [ObservableProperty]
    public partial bool ShowAdvanced { get; set; }

    /// <summary>Set by the shell (replaceable in the snapshots): the mail servers (MX) of a domain.</summary>
    public Func<string, CancellationToken, Task<IReadOnlyList<string>>>? LookupMailExchangers { get; init; } = SystemDavDns.Instance.MxAsync;

    [RelayCommand]
    private void ChooseManually()
    {
        Error = null;
        _viaChoice = true;
        Step = "choose";
    }

    /// <summary>
    /// "Weiter" after the address: a known provider (by its domain, else by its mail servers) goes to its own sign-in or
    /// the Bridge; the settings of the user's organisation win over that; everything else is looked up for IMAP.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanDiscover))]
    private async Task DetectAsync()
    {
        Error = null;
        var email = Email.Trim();
        if (!DiscoveryPlaceholders.TrySplitAddress(email, out _, out var domain))
        {
            Error = T("Bitte eine gültige E-Mail-Adresse eingeben.");
            return;
        }

        Email = email;
        _viaChoice = false;
        _mailExchangers = [];
        IsBusy = true;
        BusyText = T("Suche Servereinstellungen …");
        try
        {
            var host = MailHostRecognition.ByDomain(domain);
            DiscoveryResult? found = null;
            if (host == MailHost.Other)
            {
                found = await discovery.DiscoverAsync(email);
                if (found?.OrganizationName is null && LookupMailExchangers is { } lookup)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                    try
                    {
                        _mailExchangers = await lookup(domain, timeout.Token);
                        host = MailHostRecognition.ByMailExchangers(_mailExchangers);
                    }
                    catch (OperationCanceledException)
                    {
                        // No answer from the DNS: set up as an ordinary mail account.
                    }
                }
            }

            if (host == MailHost.Microsoft && MicrosoftAvailable)
            {
                Step = "microsoft";
                return;
            }

            if (host == MailHost.Google && GoogleAvailable)
            {
                Step = "google";
                return;
            }

            if (host == MailHost.Proton)
            {
                IsBusy = false;
                await ChooseProtonAsync();
                return;
            }

            if (found is null && host != MailHost.Other)
            {
                found = await discovery.DiscoverAsync(email); // a build without Microsoft's or Google's sign-in: IMAP, if they offer it
            }

            // Exchange without IMAP in the domain's configuration (e.g. from the organisation).
            if (found?.Config.Ews is { } ews && found.Config.PreferredIncoming is null)
            {
                Step = "exchange";
                ShowLinks(found.Config);
                ExchangeServer = ews.ServerUrl.AbsoluteUri;
                Username = DiscoveryPlaceholders.Expand(ews.UsernameTemplate, email);
                ShowServerSettings = true;
                await LoadCertificatesAsync(null);
                return;
            }

            if (found is null)
            {
                AskMailServer(domain);
                return;
            }

            Step = "imap";
            await ApplyDiscoveryAsync(email, domain, found);
        }
        catch (FormatException)
        {
            Error = T("Bitte eine gültige E-Mail-Adresse eingeben.");
        }
        finally
        {
            IsBusy = false;
            BusyText = null;
        }
    }

    public bool IsImap => Step == "imap";

    /// <summary>Exchange on premises through EWS (also behind a reverse proxy with client certificate).</summary>
    public bool IsExchange => Step == "exchange";

    /// <summary>Calendars and contacts of a Nextcloud, signed in in the browser (app password, two-factor sign-in works).</summary>
    public bool IsNextcloud => Step == "nextcloud";

    /// <summary>Set by the shell: a web client that follows redirects (Nextcloud's sign-in).</summary>
    public HttpClient? Web { get; init; }

    /// <summary>"cloud.example.com" or the full address of the Nextcloud.</summary>
    [ObservableProperty]
    public partial string NextcloudServer { get; set; } = string.Empty;

    [RelayCommand]
    private void ChooseNextcloud() => Step = "nextcloud";

    // ── Calendars and contacts only (CalDAV/CardDAV without mail) ──

    /// <summary>Calendars and/or contacts of a DAV server, no mail; invitations are left to the server (RFC 6638).</summary>
    public bool IsDav => Step == "dav";

    /// <summary>"dav.example.com" or the full address of the calendar or address book service.</summary>
    [ObservableProperty]
    public partial string DavServer { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool UseCalDav { get; set; } = true;

    [ObservableProperty]
    public partial bool UseCardDav { get; set; } = true;

    [RelayCommand]
    private void ChooseDav() => Step = "dav";

    /// <summary>
    /// A new account: the server name is looked up (SRV, /.well-known) for each chosen service; a full address is used
    /// as it is. When editing: the two addresses as shown (empty removes the service).
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanCreate))]
    private async Task SaveDavAsync()
    {
        Error = null;
        var email = Email.Trim();
        if (email.Length > 0 && (!MimeKit.MailboxAddress.TryParse(email, out var parsed) || parsed.Address != email || !email.Contains('@', StringComparison.Ordinal)))
        {
            Error = T("Bitte eine gültige E-Mail-Adresse eingeben.");
            return;
        }

        var username = Username.Trim();
        if (username.Length == 0)
        {
            Error = T("Bitte den Benutzernamen angeben.");
            return;
        }

        IsBusy = true;
        try
        {
            if (!IsEditing)
            {
                if (!UseCalDav && !UseCardDav)
                {
                    Error = T("Bitte Kalender, Kontakte oder beides wählen.");
                    return;
                }

                BusyText = T("Suche Kalender- und Kontaktdienst …");
                var (caldav, carddav) = await FindDavAsync(DavServer.Trim());
                if (caldav is null && carddav is null)
                {
                    return;
                }

                CalDavUrl = caldav ?? string.Empty;
                CardDavUrl = carddav ?? string.Empty;
            }

            var dav = new List<DavServerSettings>();
            if (!TryAddDav(dav, ServerProtocol.CalDav, CalDavUrl, username) || !TryAddDav(dav, ServerProtocol.CardDav, CardDavUrl, username))
            {
                Error = T("Die CalDAV-/CardDAV-Adresse muss mit https:// oder http:// beginnen.");
                return;
            }

            if (dav.Count == 0)
            {
                Error = T("Bitte mindestens eine CalDAV- oder CardDAV-Adresse angeben.");
                return;
            }

            var host = dav[0].ServerUrl.Host;
            var name = string.IsNullOrWhiteSpace(DisplayName) ? (email.Length > 0 ? email : username) : DisplayName.Trim();
            var label = string.IsNullOrWhiteSpace(Label) ? host : Label.Trim();
            var config = new MailProviderConfig(host, null, [], [], dav);
            BusyText = T("Verbindungen werden geprüft …");
            if (Editing is { } existing)
            {
                await setup.UpdateAsync(existing, name, label, email, config, Password.Length > 0 ? Password : null, acceptAnyCertificate: AcceptAnyCertificate);
            }
            else
            {
                var account = setup.BuildAccount(name, email, config, AcceptAnyCertificate) with { EmailAddress = email.Length > 0 ? email : null, Label = label };
                await setup.CreateAsync(account, Password);
                CreatedAccount = account;
            }

            Finished?.Invoke(this, true);
        }
        catch (AccountSetupException ex)
        {
            Error = T("Verbindung fehlgeschlagen – ") + ex.Message;
        }
        finally
        {
            IsBusy = false;
            BusyText = null;
        }
    }

    /// <summary>Where the chosen services are: a full address as it is, a server name looked up (else its root, whose /.well-known the connection tries).</summary>
    private async Task<(string? CalDav, string? CardDav)> FindDavAsync(string server)
    {
        if (server.Length == 0)
        {
            Error = T("Bitte den Server angeben, z. B. dav.example.com.");
            return (null, null);
        }

        if (server.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(server, UriKind.Absolute, out var url) || url.Scheme is not ("https" or "http"))
            {
                Error = T("Die CalDAV-/CardDAV-Adresse muss mit https:// oder http:// beginnen.");
                return (null, null);
            }

            return (UseCalDav ? url.AbsoluteUri : null, UseCardDav ? url.AbsoluteUri : null);
        }

        if (Uri.CheckHostName(server.Split(':')[0]) == UriHostNameType.Unknown)
        {
            Error = T("Bitte den Server angeben, z. B. dav.example.com.");
            return (null, null);
        }

        string[] hosts = [server];
        var domain = server.Split(':')[0];
        var caldav = UseCalDav ? await DavProbe.FindAsync(davProbeClient, hosts, "caldav", domain: domain) : null;
        var carddav = UseCardDav ? await DavProbe.FindAsync(davProbeClient, hosts, "carddav", domain: domain) : null;
        var allowed = await AllowedAsync(caldav, carddav) ?? [];
        var root = "https://" + server + "/";
        return (UseCalDav ? (allowed.Contains(caldav) && caldav is not null ? caldav.Url.AbsoluteUri : root) : null,
                UseCardDav ? (allowed.Contains(carddav) && carddav is not null ? carddav.Url.AbsoluteUri : root) : null);
    }

    /// <summary>Nextcloud: its Talk as a tab of its own in the chat (on by default; also switchable in the chat page).</summary>
    [ObservableProperty]
    public partial bool NextcloudTalk { get; set; } = true;

    /// <summary>Set once a Nextcloud account was made with <see cref="NextcloudTalk"/> on: the shell switches its chat on.</summary>
    public bool WantsChat { get; private set; }

    /// <summary>
    /// Nextcloud Login Flow v2: the browser opens, the user signs in and allows access; Nextcloud gives Neruna an app
    /// password. Then calendars and contacts are set up as an account of their own (the mail stays where it is).
    /// </summary>
    [RelayCommand]
    private async Task SignInNextcloudAsync()
    {
        if (Browser is null || Web is null)
        {
            return;
        }

        Error = null;
        IsBusy = true;
        BusyText = T("Anmeldung im Browser … (bitte dort den Zugriff erlauben)");
        try
        {
            var login = await NextcloudLoginFlow.SignInAsync(Web, NextcloudServer, Browser);
            BusyText = T("Verbindungen werden geprüft …");
            var email = Email.Trim();
            var config = new MailProviderConfig(login.Server.Host, null, [], [],
                [new DavServerSettings(ServerProtocol.CalDav, login.DavUrl, login.LoginName), new DavServerSettings(ServerProtocol.CardDav, login.DavUrl, login.LoginName)]);
            var name = string.IsNullOrWhiteSpace(DisplayName) ? login.LoginName : DisplayName.Trim();
            var account = setup.BuildAccount(name, email, config) with
            {
                EmailAddress = email.Contains('@', StringComparison.Ordinal) ? email : null,
                Label = string.IsNullOrWhiteSpace(Label) ? "Nextcloud" : Label.Trim(),
            };
            await setup.CreateAsync(account, login.AppPassword);
            CreatedAccount = account;
            WantsChat = NextcloudTalk;
            Finished?.Invoke(this, true);
        }
        catch (NextcloudLoginException ex)
        {
            Error = ex.Message;
        }
        catch (AccountSetupException ex)
        {
            Error = T("Verbindung fehlgeschlagen – ") + ex.Message;
        }
        catch (Neruna.Core.Auth.OAuthException ex)
        {
            Error = ex.Message;
        }
        finally
        {
            IsBusy = false;
            BusyText = null;
        }
    }

    /// <summary>Proton Mail through Proton Mail Bridge on this computer (IMAP/SMTP on 127.0.0.1).</summary>
    public bool IsProton => Step == "proton";

    /// <summary>Name, address, aliases and password: the same for IMAP, Exchange and Proton.</summary>
    public bool IsMailForm => IsImap || IsExchange || IsProton;

    public string PasswordLabel => IsProton ? T("Passwort aus der Bridge") : T("Passwort");

    public bool IsMicrosoft => Step == "microsoft";

    public bool IsGoogle => Step == "google";

    /// <summary>An account set up by signing in in the browser (Microsoft, Google): names only, the servers are the provider's.</summary>
    public bool IsSignInStep => IsMicrosoft || IsGoogle;

    public string SignInText => IsGoogle ? T("Bei Google anmelden") : T("Bei Microsoft anmelden");

    public string SignInNote => IsGoogle
        ? T("Die Anmeldung öffnet sich im Browser. Neruna erhält dabei kein Passwort, nur eine Berechtigung für Mail, Kalender, Kontakte und Aufgaben – sie liegt im Schlüsselbund dieses Computers.")
        : T("Die Anmeldung öffnet sich im Browser. Neruna erhält dabei kein Passwort, nur eine Berechtigung für Mail, Kalender und Kontakte – sie liegt im Schlüsselbund dieses Computers.");

    /// <summary>Google needs Neruna's app registration (client id and secret from the build); without it the choice stays off.</summary>
    public bool GoogleAvailable => setup.CanSignIn(Neruna.Core.Providers.ProviderIds.Google);

    /// <summary>
    /// While Neruna's Google app is in testing, only addresses entered as testers at Google can sign in: the dialog says
    /// how to become one.
    /// </summary>
    public bool ShowGoogleTesting => IsGoogle && !IsEditing && Neruna.Providers.Google.GoogleAccount.InTesting;

    /// <summary>
    /// A signed-in account whose services were not all allowed at the provider: which are missing and that signing in
    /// again with them ticked adds them – no need to remove and set up the account again.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNotGranted))]
    public partial string? NotGrantedNote { get; set; }

    public bool HasNotGranted => !string.IsNullOrEmpty(NotGrantedNote);

    private async Task LoadNotGrantedAsync(Account account)
    {
        try
        {
            var missing = await setup.NotGrantedAsync(account);
            NotGrantedNote = missing.Count == 0 ? null
                : F("Nicht freigegeben: {0}. Um sie hinzuzufügen, erneut anmelden und bei Google alle Häkchen setzen – das Konto bleibt, wie es ist.", string.Join(", ", missing));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Without the stored permissions (keychain locked …) there is nothing to say.
            NotGrantedNote = null;
        }
    }

    /// <summary>Back to the address (or to the kinds, when one was chosen there): for a new account.</summary>
    public bool CanGoBack => !IsAddressStep && !IsEditing;

    /// <summary>Microsoft 365 needs Neruna's app registration; without its client id the choice stays off.</summary>
    public bool MicrosoftAvailable => setup.CanSignIn(Neruna.Core.Providers.ProviderIds.Graph);

    /// <summary>Set by the shell: opens the sign-in page in the system browser.</summary>
    public Neruna.Core.Auth.IBrowserLauncher? Browser { get; init; }

    [RelayCommand]
    private void ChooseImap() => Step = "imap";

    /// <summary>"Mit Neruna Cloud verbinden": the organisation sets up the accounts; the shell opens Einstellungen → Neruna Cloud.</summary>
    public event EventHandler? CloudRequested;

    /// <summary>Offered when adding (not when editing an account).</summary>
    public bool CanChooseCloud => Editing is null && CloudRequested is not null;

    [RelayCommand]
    private void ChooseCloud() => CloudRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private async Task ChooseProtonAsync()
    {
        Step = "proton";
        ShowServerSettings = true;

        // The Bridge's own defaults until the search finds others.
        ImapPort = ProtonBridge.DefaultImapPort.ToString(CultureInfo.InvariantCulture);
        SmtpPort = ProtonBridge.DefaultSmtpPort.ToString(CultureInfo.InvariantCulture);
        ImapSecurity = SmtpSecurity = SocketSecurity.StartTls;
        await DetectBridgeAsync();
    }

    [RelayCommand]
    private async Task ChooseExchangeAsync()
    {
        Step = "exchange";
        ShowServerSettings = true;
        await LoadCertificatesAsync(null);
    }

    [RelayCommand]
    private void ChooseMicrosoft()
    {
        if (MicrosoftAvailable)
        {
            Step = "microsoft";
        }
    }

    [RelayCommand]
    private void ChooseGoogle()
    {
        if (GoogleAvailable)
        {
            Step = "google";
        }
    }

    [RelayCommand]
    private void Back()
    {
        Error = null;
        ShowServerSettings = false;
        if (IsChoosing)
        {
            _viaChoice = false;
        }

        Step = _viaChoice ? "choose" : "address";
    }

    /// <summary>
    /// Sign-in in the browser; then the account (mail, calendar, contacts) is set up with the name and address
    /// Microsoft or Google reports. Editing: sign in again (e.g. after the password changed) and keep the account.
    /// </summary>
    [RelayCommand]
    private async Task SignInAsync()
    {
        if (Browser is null)
        {
            return;
        }

        Error = null;
        IsBusy = true;
        BusyText = T("Anmeldung im Browser …");
        var loginHint = string.IsNullOrWhiteSpace(Email) ? null : Email.Trim();
        try
        {
            if (Editing is { } existing)
            {
                await setup.SignInAgainAsync(existing, string.IsNullOrWhiteSpace(DisplayName) ? existing.DisplayName : DisplayName.Trim(), Label, loginHint, Browser);
            }
            else
            {
                CreatedAccount = await setup.CreateBySignInAsync(IsGoogle ? Neruna.Core.Providers.ProviderIds.Google : Neruna.Core.Providers.ProviderIds.Graph,
                    DisplayName, Label, loginHint, Browser);
            }

            Finished?.Invoke(this, true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Whatever goes wrong (browser, keychain, the provider): a message in the dialog, never a crash.
            Error = ex is Neruna.Core.Auth.OAuthException or AccountSetupException
                ? ex.Message
                : F("Anmeldung fehlgeschlagen: {0}", ex.Message);
        }
        finally
        {
            IsBusy = false;
            BusyText = null;
        }
    }

    /// <summary>Editing a Microsoft or Google account: only the names (the servers are the provider's).</summary>
    [RelayCommand]
    private async Task SaveMicrosoftAsync()
    {
        if (Editing is { } existing && CheckReplyTo())
        {
            await setup.RenameAsync(existing, string.IsNullOrWhiteSpace(DisplayName) ? existing.DisplayName : DisplayName.Trim(), Label);
            await SaveReplyToAsync(existing.Id);
            Finished?.Invoke(this, true);
        }
    }

    /// <summary>Raised with true when an account was created, false when cancelled.</summary>
    public event EventHandler<bool>? Finished;

    /// <summary>The account just set up (not when editing): the shell shows it at once and syncs it first.</summary>
    public Account? CreatedAccount { get; private set; }

    public static IReadOnlyList<SocketSecurity> SecurityOptions { get; } = [SocketSecurity.SslOnConnect, SocketSecurity.StartTls, SocketSecurity.None];

    [ObservableProperty]
    public partial string DisplayName { get; set; } = string.Empty;

    /// <summary>Optional name of the account in Neruna (folder tree, lists) instead of the e-mail address.</summary>
    [ObservableProperty]
    public partial string Label { get; set; } = string.Empty;

    /// <summary>Further sender addresses of this mailbox (the mail server has to allow them).</summary>
    public System.Collections.ObjectModel.ObservableCollection<AliasRow> Aliases { get; } = [];

    [RelayCommand]
    private void AddAlias() => Aliases.Add(new AliasRow { DisplayName = DisplayName });

    [RelayCommand]
    private void RemoveAlias(AliasRow row) => Aliases.Remove(row);

    /// <summary>"Konto bearbeiten": the account being changed (its servers prefilled; an empty password keeps the old one).</summary>
    public Account? Editing { get; private set; }

    public bool IsEditing => Editing is not null;

    /// <summary>Set up by the organisation: servers, sender and aliases are read-only here.</summary>
    public bool IsCloud => Editing?.IsFromCloud == true;

    /// <summary>
    /// "Jedes Zertifikat akzeptieren": for test servers with a self-signed certificate. Not offered for accounts from
    /// Neruna Cloud – their servers must have proper certificates.
    /// </summary>
    [ObservableProperty]
    public partial bool AcceptAnyCertificate { get; set; }

    public string Title => IsEditing ? T("Konto bearbeiten") : T("Konto hinzufügen");

    public string SaveText => IsEditing ? T("Speichern") : T("Konto hinzufügen");

    public string Subtitle => IsAddressStep && !IsEditing
        ? T("Geben Sie Ihre E-Mail-Adresse ein – Neruna erkennt den Anbieter und sucht die Einstellungen selbst.")
        : IsChoosing && !IsEditing
        ? T("Welche Art von Konto möchten Sie einrichten?")
        : IsMailServerStep
        ? T("Für diese Adresse sind keine Einstellungen veröffentlicht. Wie heisst Ihr Mailserver? Neruna prüft ihn und sucht dort auch Kalender und Kontakte.")
        : IsMicrosoft
            ? T("Mail, Kalender und Kontakte Ihres Microsoft-Kontos – angemeldet wird im Browser.")
            : IsGoogle
            ? T("Gmail, Google Kalender, Kontakte und Google Tasks – angemeldet wird im Browser.")
            : IsDav
            ? IsEditing
                ? T("Namen, Passwort und Adressen ändern. Die Verbindungen werden vor dem Speichern geprüft; Termine und Kontakte bleiben erhalten. Leeres Kalender- oder Kontaktfeld entfernt diesen Dienst.")
                : T("Nur Kalender (CalDAV), nur Kontakte (CardDAV) oder beides – ohne E-Mail. Einladungen verschickt der Server, wenn er das kann (z. B. SOGo, Nextcloud).")
            : IsNextcloud
            ? T("Kalender, Kontakte und Talk Ihrer Nextcloud – angemeldet wird im Browser, auch mit Zwei-Faktor-Anmeldung. Die E-Mail richten Sie als eigenes Konto ein.")
            : IsProton
            ? T("Proton Mail über die Proton Mail Bridge auf diesem Computer. Die Bridge braucht ein kostenpflichtiges Proton-Abo; Kalender und Kontakte bietet sie nicht an.")
            : IsExchange && !IsCloud
            ? IsEditing
                ? T("Namen, Passwort, Server und Zertifikat ändern. Die Verbindung wird vor dem Speichern geprüft; Mails, Termine und Kontakte bleiben erhalten.")
                : T("E-Mail, Kalender und Kontakte eines Exchange-Servers (2013 oder neuer) über Exchange Web Services – auch hinter einem Reverse Proxy mit Client-Zertifikat.")
            : IsCloud
        ? T("Die Verbindungen werden vor dem Speichern geprüft; Mails, Termine und Kontakte bleiben erhalten.")
        : IsEditing
        ? T("Namen, Passwort und Server ändern. Die Verbindungen werden vor dem Speichern geprüft; Mails, Termine und Kontakte bleiben erhalten. Leeres Kalender- oder Kontaktfeld entfernt diesen Dienst.")
        : T("E-Mail (IMAP/SMTP), Kalender (CalDAV) und Kontakte (CardDAV) – z. B. SOGo, Nextcloud, Mailcow oder Ihr Provider. Die Servereinstellungen werden automatisch gesucht.");

    public string PasswordHint => IsEditing ? T("leer lassen = unverändert") : string.Empty;

    /// <summary>Shows an existing account for editing: names and the servers its connections describe.</summary>
    public void LoadForEditing(Account account)
    {
        ArgumentNullException.ThrowIfNull(account);
        Editing = account;
        var ews = account.Connections.FirstOrDefault(c => c.ProviderId == Neruna.Core.Providers.ProviderIds.Ews);
        var bridge = account.Connections.FirstOrDefault(c => c.Settings.GetValueOrDefault(ImapSettings.KindKey) == ImapSettings.ProtonBridgeKind);
        Step = setup.IsSignedIn(account)
            ? account.Connections.Any(c => c.ProviderId == Neruna.Core.Providers.ProviderIds.Google) ? "google" : "microsoft"
            : ews is not null ? "exchange" : bridge is not null ? "proton"
            : account.Connections.Count > 0 && account.Connections.All(c => c.ProviderId is Neruna.Core.Providers.ProviderIds.CalDav or Neruna.Core.Providers.ProviderIds.CardDav) ? "dav"
            : "imap";
        _bridgeFingerprints = bridge?.Settings.GetValueOrDefault(TlsCertificates.PinnedCertificateKey)?.Split(',', StringSplitOptions.RemoveEmptyEntries) ?? [];
        DisplayName = account.DisplayName;
        Label = account.Label ?? string.Empty;
        _ = LoadReplyToAsync(account);
        _ = LoadNotGrantedAsync(account);
        Aliases.Clear();
        foreach (var alias in account.Aliases ?? [])
        {
            Aliases.Add(new AliasRow { Email = alias.Email, DisplayName = alias.DisplayName });
        }

        ShowAdvanced = Aliases.Count > 0;

        Email = account.EmailAddress ?? string.Empty;
        _linkSettings = account.Connections.Select(c => c.Settings).FirstOrDefault(s => s.Keys.Any(k => k.StartsWith("provider.", StringComparison.Ordinal)))
            ?.Where(p => p.Key.StartsWith("provider.", StringComparison.Ordinal)).ToDictionary(p => p.Key, p => p.Value) ?? [];
        ProviderLinkItems.Clear();
        foreach (var link in ProviderLinks.Of(account))
        {
            ProviderLinkItems.Add(link);
        }

        HasProviderLinks = ProviderLinkItems.Count > 0;

        var config = setup.Describe(account);
        ImapHost = SmtpHost = string.Empty;
        if (config.IncomingServers.FirstOrDefault() is { } imap)
        {
            ImapHost = imap.Host;
            ImapPort = imap.Port.ToString(CultureInfo.InvariantCulture);
            ImapSecurity = imap.Security;
            Username = imap.UsernameTemplate;
        }

        if (config.OutgoingServers.FirstOrDefault() is { } smtp)
        {
            SmtpHost = smtp.Host;
            SmtpPort = smtp.Port.ToString(CultureInfo.InvariantCulture);
            SmtpSecurity = smtp.Security;
        }

        CalDavUrl = config.CalDav?.ServerUrl.AbsoluteUri ?? string.Empty;
        CardDavUrl = config.CardDav?.ServerUrl.AbsoluteUri ?? string.Empty;
        AcceptAnyCertificate = account.Connections.Any(c => Neruna.Core.Security.TlsCertificates.AcceptsAnyCertificate(c.Settings));
        ShowAdvanced |= AcceptAnyCertificate;
        if (ews is not null)
        {
            var settings = EwsConnectionFactory.SettingsOf(ews);
            ExchangeServer = settings.Url.AbsoluteUri;
            Username = settings.Username;
            ExchangeAuthentication = AuthenticationChoices.First(c => c.Value == settings.Authentication);
            _ = LoadCertificatesAsync(TlsCertificates.ClientCertificateOf(ews.Settings));
        }

        if (Username.Length == 0)
        {
            Username = config.DavServers.FirstOrDefault()?.UsernameTemplate ?? string.Empty;
        }

        ShowServerSettings = true;
        OnPropertyChanged(nameof(IsEditing));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(SaveText));
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(IsCloud));
        OnPropertyChanged(nameof(PasswordHint));
        CreateCommand.NotifyCanExecuteChanged();
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DiscoverCommand), nameof(DetectCommand), nameof(FindMailServerCommand))]
    public partial string Email { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateCommand), nameof(SaveDavCommand))]
    public partial string Password { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool ShowServerSettings { get; set; }

    [ObservableProperty]
    public partial string? DiscoverySource { get; set; }

    /// <summary>Webmail, instructions and support of the provider, from its configuration (kept with the account).</summary>
    public System.Collections.ObjectModel.ObservableCollection<LinkItem> ProviderLinkItems { get; } = [];

    [ObservableProperty]
    public partial bool HasProviderLinks { get; set; }

    /// <summary>What the provider says to switch on first (e.g. IMAP in the webmail settings); null if nothing.</summary>
    [ObservableProperty]
    public partial LinkItem? EnableHint { get; set; }

    private Dictionary<string, string> _linkSettings = [];

    private void ShowLinks(MailProviderConfig config)
    {
        _linkSettings = new Dictionary<string, string>(ProviderLinks.ToSettings(config));
        ProviderLinkItems.Clear();
        foreach (var link in ProviderLinks.Of(config))
        {
            ProviderLinkItems.Add(link);
        }

        EnableHint = config.Enable is { } enable ? ProviderLinks.Item(enable) : null;
        HasProviderLinks = ProviderLinkItems.Count > 0;
    }

    [RelayCommand]
    private async Task OpenLinkAsync(LinkItem link)
    {
        if (Browser is not null)
        {
            try
            {
                await Browser.OpenAsync(link.Url);
            }
            catch (Neruna.Core.Auth.OAuthException)
            {
                Error = link.Url.AbsoluteUri; // no browser: at least the address to copy
            }
        }
    }

    [ObservableProperty]
    public partial string ImapHost { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ImapPort { get; set; } = "993";

    [ObservableProperty]
    public partial SocketSecurity ImapSecurity { get; set; } = SocketSecurity.SslOnConnect;

    [ObservableProperty]
    public partial string SmtpHost { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SmtpPort { get; set; } = "587";

    [ObservableProperty]
    public partial SocketSecurity SmtpSecurity { get; set; } = SocketSecurity.StartTls;

    [ObservableProperty]
    public partial string Username { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CalDavUrl { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CardDavUrl { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DiscoverCommand), nameof(DetectCommand), nameof(CreateCommand), nameof(SaveDavCommand), nameof(FindMailServerCommand))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string? BusyText { get; set; }

    [ObservableProperty]
    public partial string? Error { get; set; }

    [RelayCommand(CanExecute = nameof(CanDiscover))]
    private async Task DiscoverAsync()
    {
        Error = null;
        IsBusy = true;
        BusyText = T("Suche Servereinstellungen …");
        try
        {
            var email = Email.Trim();
            if (!DiscoveryPlaceholders.TrySplitAddress(email, out _, out var domain))
            {
                Error = T("Bitte eine gültige E-Mail-Adresse eingeben.");
                return;
            }

            if (await discovery.DiscoverAsync(email) is { } found)
            {
                await ApplyDiscoveryAsync(email, domain, found);
            }
            else
            {
                AskMailServer(domain);
            }
        }
        catch (FormatException)
        {
            Error = T("Bitte eine gültige E-Mail-Adresse eingeben.");
        }
        finally
        {
            IsBusy = false;
            BusyText = null;
        }
    }

    /// <summary>The found settings in the form (or a guess to check), then calendar and contacts looked for.</summary>
    private async Task ApplyDiscoveryAsync(string email, string domain, DiscoveryResult? result)
    {
        if (result is null)
        {
            DiscoverySource = null;
            ImapHost = SmtpHost = "mail." + domain;
            Username = email;
            Error = T("Keine automatische Konfiguration gefunden. Bitte Serverdaten prüfen.");
        }
        else
        {
            Apply(result);
        }

        await LookForDavAsync(domain);
        ShowServerSettings = true;
    }

    // ── No configuration found: the mail server asked for, its ports tried, calendar and contacts looked for there. ──

    /// <summary>"Wie heisst Ihr Mailserver?": shown when neither the domain nor a directory knows the settings.</summary>
    public bool IsMailServerStep => Step == "mailserver";

    /// <summary>The mail server's name, suggested from the domain's mail servers (MX), else "mail.&lt;domain&gt;".</summary>
    [ObservableProperty]
    public partial string MailServer { get; set; } = string.Empty;

    /// <summary>Set by the shell (replaceable in the snapshots and tests): whether a port of a host takes connections.</summary>
    public Func<string, int, CancellationToken, Task<bool>>? ProbePort { get; init; }

    private IReadOnlyList<string> _mailExchangers = [];

    // The mail server calendar and contacts were last looked for on: saving with another one looks again.
    private string? _davLookedOn;

    private void AskMailServer(string domain)
    {
        // Own servers (Mailcow, iRedMail …) usually receive their mail themselves: the first MX is the best guess.
        MailServer = _mailExchangers.FirstOrDefault(h => !string.IsNullOrWhiteSpace(h))?.TrimEnd('.') ?? "mail." + domain;
        Step = "mailserver";
    }

    /// <summary>"Weiter" after the mail server: its ports tried, then calendar and contacts looked for on it.</summary>
    [RelayCommand(CanExecute = nameof(CanDiscover))]
    private async Task FindMailServerAsync()
    {
        Error = null;
        var email = Email.Trim();
        var server = MailServer.Trim().TrimEnd('.');
        if (!DiscoveryPlaceholders.TrySplitAddress(email, out _, out var domain))
        {
            Error = T("Bitte eine gültige E-Mail-Adresse eingeben.");
            return;
        }

        if (server.Length == 0 || Uri.CheckHostName(server) == UriHostNameType.Unknown)
        {
            Error = T("Bitte den Mailserver angeben, z. B. mail.example.com.");
            return;
        }

        IsBusy = true;
        BusyText = F("Prüfe {0} …", server);
        try
        {
            if (await MailServerProbe.FindAsync(server, ProbePort) is not { } ports)
            {
                Error = F("{0} antwortet nicht als Mailserver (IMAP). Bitte den Namen prüfen oder die Einstellungen selbst eintragen.", server);
                return;
            }

            MailServer = server;
            ImapHost = SmtpHost = server;
            ImapPort = ports.ImapPort.ToString(CultureInfo.InvariantCulture);
            ImapSecurity = ports.ImapSecurity;
            SmtpPort = ports.SmtpPort.ToString(CultureInfo.InvariantCulture);
            SmtpSecurity = ports.SmtpSecurity;
            Username = email;
            DiscoverySource = F("Einstellungen auf {0} geprüft – das Passwort wird beim Hinzufügen getestet.", server);
            Step = "imap";
            await LookForDavAsync(domain);
            ShowServerSettings = true;
        }
        finally
        {
            IsBusy = false;
            BusyText = null;
        }
    }

    /// <summary>"Selbst eintragen": the empty form with a guess, as before.</summary>
    [RelayCommand]
    private async Task EnterServerManuallyAsync()
    {
        Error = null;
        var email = Email.Trim();
        if (!DiscoveryPlaceholders.TrySplitAddress(email, out _, out var domain))
        {
            Error = T("Bitte eine gültige E-Mail-Adresse eingeben.");
            return;
        }

        Step = "imap";
        DiscoverySource = null;
        ImapHost = SmtpHost = MailServer.Trim().Length > 0 ? MailServer.Trim() : "mail." + domain;
        Username = email;
        IsBusy = true;
        try
        {
            await LookForDavAsync(domain);
        }
        finally
        {
            IsBusy = false;
            BusyText = null;
        }

        ShowServerSettings = true;
    }

    /// <summary>
    /// Calendar and contacts not in the configuration: looked for on the mail server first (Mailcow, iRedMail and most
    /// SOGo setups have them there), then on the domain – many SOGo/Nextcloud setups publish them only via /.well-known.
    /// </summary>
    private async Task LookForDavAsync(string domain)
    {
        var mailServer = ImapHost.Trim();
        _davLookedOn = mailServer;
        if (CalDavUrl.Length > 0 && CardDavUrl.Length > 0)
        {
            return;
        }

        BusyText = T("Suche Kalender- und Kontaktdienst …");
        string[] hosts = [mailServer, domain];
        var caldav = CalDavUrl.Length == 0 ? await DavProbe.FindAsync(davProbeClient, hosts, "caldav", domain: domain) : null;
        var carddav = CardDavUrl.Length == 0 ? await DavProbe.FindAsync(davProbeClient, hosts, "carddav", domain: domain) : null;
        if (await AllowedAsync(caldav, carddav) is { } allowed)
        {
            CalDavUrl = allowed.Contains(caldav) ? caldav!.Url.AbsoluteUri : CalDavUrl;
            CardDavUrl = allowed.Contains(carddav) ? carddav!.Url.AbsoluteUri : CardDavUrl;
        }
    }

    /// <summary>
    /// The found services that may be used. One that a server redirected to another host would get the password there:
    /// the user decides, once for both (unless it is the mail server itself, which has the password anyway).
    /// </summary>
    private async Task<HashSet<DavProbeResult?>?> AllowedAsync(DavProbeResult? caldav, DavProbeResult? carddav)
    {
        var found = new HashSet<DavProbeResult?> { caldav, carddav };
        found.Remove(null);
        var elsewhere = found.Where(f => f!.IsElsewhere && !f.Url.Host.Equals(ImapHost.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        if (elsewhere.Count == 0)
        {
            return found;
        }

        var targets = string.Join("\n", elsewhere.Select(f => f!.Url.AbsoluteUri).Distinct(StringComparer.Ordinal));
        var allow = await (AskRedirect?.Invoke(T("Weiterleitung erlauben?"),
            F("{0} leitet Kalender bzw. Kontakte an einen anderen Server weiter:\n\n{1}\n\nNeruna meldet sich dort mit Ihrem Benutzernamen und Passwort an. Erlauben Sie das nur, wenn Sie diesen Server kennen.", elsewhere[0]!.ProbedHost, targets))
            ?? Task.FromResult(false));
        if (!allow)
        {
            found.ExceptWith(elsewhere);
        }

        return found;
    }

    /// <summary>Set by the shell: asks a yes/no question (title, message); without it, redirects elsewhere are not used.</summary>
    public Func<string, string, Task<bool>>? AskRedirect { get; init; }

    private bool CanDiscover() => !IsBusy && Email.Contains('@', StringComparison.Ordinal);

    [RelayCommand(CanExecute = nameof(CanCreate))]
    private async Task CreateAsync()
    {
        Error = null;
        var email = Email.Trim();
        if (!DiscoveryPlaceholders.TrySplitAddress(email, out _, out var domain))
        {
            Error = T("Bitte eine gültige E-Mail-Adresse eingeben.");
            return;
        }

        var username = Username.Trim().Length > 0 ? Username.Trim() : email;
        var incoming = new List<MailServerSettings>();
        var outgoing = new List<MailServerSettings>();
        var dav = new List<DavServerSettings>();
        var options = new Dictionary<string, string>();
        if (IsExchange)
        {
            // Left empty: the address from the domain's configuration or Neruna's directory, if it has one.
            var url = EwsSettings.ParseServer(ExchangeServer);
            if (url is null && string.IsNullOrWhiteSpace(ExchangeServer))
            {
                IsBusy = true;
                BusyText = T("Suche Servereinstellungen …");
                try
                {
                    var discovered = await discovery.DiscoverAsync(email);
                    if (discovered is not null)
                    {
                        ShowLinks(discovered.Config);
                    }

                    if (discovered?.Config.Ews is { } found)
                    {
                        url = found.ServerUrl;
                        ExchangeServer = url.AbsoluteUri;
                        if (Username.Trim().Length == 0)
                        {
                            username = DiscoveryPlaceholders.Expand(found.UsernameTemplate, email);
                            Username = username;
                        }
                    }
                }
                finally
                {
                    IsBusy = false;
                    BusyText = null;
                }
            }

            if (url is null)
            {
                Error = T("Bitte den Exchange-Server angeben, z. B. mail.example.com.");
                return;
            }

            dav.Add(new DavServerSettings(ServerProtocol.Ews, url, username));
            if (ExchangeAuthentication.Value != EwsAuthentication.Automatic)
            {
                options[EwsSettings.AuthenticationKey] = ExchangeAuthentication.Value.ToString();
            }

            if (SelectedCertificate?.Value is { } certificate)
            {
                options[TlsCertificates.ClientCertificateKey] = certificate;
            }
        }
        else if (ImapHost.Trim().Length > 0)
        {
            if (IsProton)
            {
                ImapHost = SmtpHost = ProtonBridge.Host;
                if (_bridgeFingerprints.Count == 0 && int.TryParse(ImapPort, NumberStyles.None, CultureInfo.InvariantCulture, out var bridgeImap)
                    && int.TryParse(SmtpPort, NumberStyles.None, CultureInfo.InvariantCulture, out var bridgeSmtp))
                {
                    _bridgeFingerprints = await ProtonBridge.FingerprintsAsync(bridgeImap, ImapSecurity, bridgeSmtp, SmtpSecurity);
                }

                foreach (var (key, value) in ProtonBridge.ConnectionOptions(_bridgeFingerprints))
                {
                    options[key] = value;
                }
            }

            if (!int.TryParse(ImapPort, NumberStyles.None, CultureInfo.InvariantCulture, out var imapPort)
                || !int.TryParse(SmtpPort, NumberStyles.None, CultureInfo.InvariantCulture, out var smtpPort))
            {
                Error = T("Ports müssen Zahlen sein.");
                return;
            }

            incoming.Add(new MailServerSettings(ServerProtocol.Imap, ImapHost.Trim(), imapPort, ImapSecurity, AuthScheme.PasswordCleartext, username));
            outgoing.Add(new MailServerSettings(ServerProtocol.Smtp, SmtpHost.Trim(), smtpPort, SmtpSecurity, AuthScheme.PasswordCleartext, username));
        }

        // The mail server was changed by hand after calendar and contacts were looked for: look again on the new one.
        if (IsImap && !IsEditing && _davLookedOn is not null && (CalDavUrl.Trim().Length == 0 || CardDavUrl.Trim().Length == 0)
            && !ImapHost.Trim().Equals(_davLookedOn, StringComparison.OrdinalIgnoreCase))
        {
            IsBusy = true;
            try
            {
                CalDavUrl = CalDavUrl.Trim();
                CardDavUrl = CardDavUrl.Trim();
                await LookForDavAsync(domain);
            }
            finally
            {
                IsBusy = false;
                BusyText = null;
            }
        }

        if (!IsExchange && (!TryAddDav(dav, ServerProtocol.CalDav, CalDavUrl, username) || !TryAddDav(dav, ServerProtocol.CardDav, CardDavUrl, username)))
        {
            Error = T("Die CalDAV-/CardDAV-Adresse muss mit https:// oder http:// beginnen.");
            return;
        }

        // Exchange sends with the mailbox's primary address and the name from its directory: no name, no aliases here.
        var name = IsExchange ? (Editing?.DisplayName ?? email) : string.IsNullOrWhiteSpace(DisplayName) ? email : DisplayName.Trim();
        var config = new MailProviderConfig(domain, null, incoming, outgoing, dav);
        var label = string.IsNullOrWhiteSpace(Label) ? null : Label.Trim();
        var aliases = new List<MailIdentity>();
        foreach (var row in Aliases.Where(r => !IsExchange && !string.IsNullOrWhiteSpace(r.Email)))
        {
            var address = row.Email.Trim();
            if (!MimeKit.MailboxAddress.TryParse(address, out var parsed) || parsed.Address != address || !address.Contains('@', StringComparison.Ordinal))
            {
                Error = F("«{0}» ist keine gültige E-Mail-Adresse.", address);
                ShowAdvanced = true;
                return;
            }

            if (!string.Equals(address, email, StringComparison.OrdinalIgnoreCase) && aliases.All(a => !string.Equals(a.Email, address, StringComparison.OrdinalIgnoreCase)))
            {
                aliases.Add(new MailIdentity(address, string.IsNullOrWhiteSpace(row.DisplayName) ? name : row.DisplayName.Trim()));
            }
        }

        foreach (var (key, value) in _linkSettings)
        {
            options.TryAdd(key, value);
        }

        if (!CheckReplyTo())
        {
            return;
        }

        var account = setup.BuildAccount(name, email, config, AcceptAnyCertificate && !IsCloud, options) with { Label = label, Aliases = aliases.Count > 0 ? aliases : null };
        if (account.Connections.Count == 0)
        {
            Error = T("Bitte mindestens einen IMAP-Server oder eine CalDAV-/CardDAV-Adresse angeben.");
            return;
        }

        IsBusy = true;
        BusyText = T("Verbindungen werden geprüft …");
        try
        {
            if (Editing is { } existing)
            {
                await setup.UpdateAsync(existing with { Aliases = account.Aliases }, name, label, email, config, Password.Length > 0 && NeedsPassword ? Password : null,
                    acceptAnyCertificate: AcceptAnyCertificate && !IsCloud, options: options);
                await SaveReplyToAsync(existing.Id);
            }
            else
            {
                await setup.CreateAsync(account, NeedsPassword ? Password : null);
                await SaveReplyToAsync(account.Id);
                CreatedAccount = account;
            }

            Finished?.Invoke(this, true);
        }
        catch (AccountSetupException ex)
        {
            Error = T("Verbindung fehlgeschlagen – ") + ex.Message;

            // Calendar or contacts refused the password while mail may take it: often an app password is needed.
            if (ex.InnerException is System.Security.Authentication.AuthenticationException)
            {
                Error += " " + T("Ist es eine Nextcloud mit Zwei-Faktor-Anmeldung? Dann braucht es für Kalender und Kontakte ein App-Passwort – einfacher: CalDAV/CardDAV hier leer lassen und Kalender und Kontakte als Kontoart «Nextcloud» einrichten (Anmeldung im Browser).");
            }
        }
        finally
        {
            IsBusy = false;
            BusyText = null;
        }
    }

    private bool CanCreate() => !IsBusy && (IsEditing || Password.Length > 0 || !NeedsPassword);

    [RelayCommand]
    private void Cancel() => Finished?.Invoke(this, false);

    // ── Proton Mail Bridge ──

    private IReadOnlyList<string> _bridgeFingerprints = [];

    /// <summary>What the search found (or not), shown in the Proton step.</summary>
    [ObservableProperty]
    public partial string? BridgeStatus { get; set; }

    [ObservableProperty]
    public partial bool BridgeFound { get; set; }

    /// <summary>
    /// Looks for the Bridge: its usual ports first, then every port open on this computer. Fills in ports and
    /// encryption and remembers the Bridge's certificate.
    /// </summary>
    [RelayCommand]
    private async Task DetectBridgeAsync()
    {
        Error = null;
        IsBusy = true;
        BusyText = T("Suche Proton Mail Bridge …");
        try
        {
            var found = await ProtonBridge.DetectAsync();
            ImapHost = SmtpHost = ProtonBridge.Host;
            if (found.Imap is { } imap)
            {
                ImapPort = imap.Port.ToString(CultureInfo.InvariantCulture);
                ImapSecurity = imap.Security;
            }

            if (found.Smtp is { } smtp)
            {
                SmtpPort = smtp.Port.ToString(CultureInfo.InvariantCulture);
                SmtpSecurity = smtp.Security;
            }

            _bridgeFingerprints = [.. new[] { found.Imap?.CertificateFingerprint, found.Smtp?.CertificateFingerprint }.OfType<string>().Distinct()];
            BridgeFound = found.IsComplete;
            BridgeStatus = found.IsComplete
                ? F("Bridge gefunden: IMAP Port {0}, SMTP Port {1}.", found.Imap!.Port, found.Smtp!.Port)
                : found.Imap is not null
                    ? found.SmtpCandidates.Count > 0
                        ? F("Bridge gefunden (IMAP Port {0}), SMTP nicht eindeutig – in Frage kommen die Ports {1}. Bitte den SMTP-Port aus der Bridge eintragen.", found.Imap.Port, string.Join(", ", found.SmtpCandidates))
                        : F("Bridge gefunden (IMAP Port {0}), aber kein SMTP. Bitte den SMTP-Port aus der Bridge eintragen.", found.Imap.Port)
                    : T("Keine Bridge gefunden. Läuft die Proton Mail Bridge, und ist Ihr Konto dort angemeldet? Danach erneut suchen – oder die Ports aus der Bridge unten eintragen.");
        }
        finally
        {
            IsBusy = false;
            BusyText = null;
        }
    }

    // ── Exchange (EWS) ──

    /// <summary>Here, not in XAML: a backslash there would be read as an escape.</summary>
    public static string ExchangeUserHint => T("anna@example.com oder FIRMA\\anna – leer = E-Mail-Adresse");

    /// <summary>"mail.example.com" or the full EWS address.</summary>
    [ObservableProperty]
    public partial string ExchangeServer { get; set; } = string.Empty;

    public static IReadOnlyList<Choice<EwsAuthentication>> AuthenticationChoices { get; } =
    [
        new(EwsAuthentication.Automatic, T("Automatisch (Kerberos/NTLM oder Basic)")),
        new(EwsAuthentication.Basic, T("Basic (für Reverse Proxys)")),
        new(EwsAuthentication.CertificateOnly, T("Nur Client-Zertifikat, ohne Passwort")),
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NeedsPassword))]
    [NotifyCanExecuteChangedFor(nameof(CreateCommand))]
    public partial Choice<EwsAuthentication> ExchangeAuthentication { get; set; } = AuthenticationChoices[0];

    /// <summary>False for Exchange with the client certificate alone.</summary>
    public bool NeedsPassword => !IsExchange || ExchangeAuthentication.Value != EwsAuthentication.CertificateOnly;

    /// <summary>"Kein Client-Zertifikat", the system's certificates (Windows, macOS) and the one the account uses or was imported.</summary>
    public System.Collections.ObjectModel.ObservableCollection<Choice<string?>> CertificateChoices { get; } = [];

    [ObservableProperty]
    public partial Choice<string?>? SelectedCertificate { get; set; }

    [ObservableProperty]
    public partial bool IsCertificatePasswordVisible { get; set; }

    [ObservableProperty]
    public partial string CertificatePassword { get; set; } = string.Empty;

    private byte[]? _pendingCertificate;

    private async Task LoadCertificatesAsync(string? current)
    {
        CertificateChoices.Clear();
        CertificateChoices.Add(new Choice<string?>(null, T("Kein Client-Zertifikat")));
        foreach (var system in ClientCertificates.SystemCertificates())
        {
            CertificateChoices.Add(new Choice<string?>(system.Reference, system.DisplayName));
        }

        if (current is not null && CertificateChoices.All(c => c.Value != current))
        {
            var info = Certificates is null ? null : await Certificates.DescribeAsync(current);
            CertificateChoices.Add(new Choice<string?>(current, info?.DisplayName ?? T("Zertifikat fehlt auf diesem Gerät – bitte neu wählen")));
        }

        SelectedCertificate = CertificateChoices.FirstOrDefault(c => c.Value == current) ?? CertificateChoices[0];
    }

    /// <summary>A .p12/.pfx file: kept in the keychain (with its password) and chosen for this account.</summary>
    [RelayCommand]
    private async Task ImportCertificateAsync()
    {
        if (Files is null || Certificates is null || (await Files.PickFilesAsync(T("Client-Zertifikat wählen (.p12, .pfx)"))).FirstOrDefault() is not { } path)
        {
            return;
        }

        try
        {
            _pendingCertificate = await File.ReadAllBytesAsync(path);
        }
        catch (IOException ex)
        {
            Error = F("«{0}» konnte nicht gelesen werden: {1}", Path.GetFileName(path), ex.Message);
            return;
        }

        CertificatePassword = string.Empty;
        await ImportPendingAsync(string.Empty);
    }

    [RelayCommand]
    private Task ConfirmCertificateAsync() => ImportPendingAsync(CertificatePassword);

    [RelayCommand]
    private void CancelCertificate()
    {
        _pendingCertificate = null;
        IsCertificatePasswordVisible = false;
    }

    private async Task ImportPendingAsync(string password)
    {
        if (_pendingCertificate is not { } data || Certificates is null)
        {
            return;
        }

        Error = null;
        try
        {
            var info = await Certificates.ImportAsync(data, password);
            _pendingCertificate = null;
            IsCertificatePasswordVisible = false;
            var choice = CertificateChoices.FirstOrDefault(c => c.Value == info.Reference) ?? new Choice<string?>(info.Reference, info.DisplayName);
            if (!CertificateChoices.Contains(choice))
            {
                CertificateChoices.Add(choice);
            }

            SelectedCertificate = choice;
        }
        catch (CertificatePasswordException) when (password.Length == 0)
        {
            IsCertificatePasswordVisible = true; // protected by a password: ask for it
        }
        catch (Exception ex) when (ex is CertificatePasswordException or FormatException)
        {
            Error = ex.Message;
        }
    }

    private static bool TryAddDav(List<DavServerSettings> target, ServerProtocol protocol, string url, string username)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return true;
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
        {
            return false;
        }

        target.Add(new DavServerSettings(protocol, uri, username));
        return true;
    }

    private void Apply(DiscoveryResult result)
    {
        ShowLinks(result.Config);
        DiscoverySource = result.OrganizationName is { } org
            ? F("Konfiguration von {0} (Neruna) übernommen", org)
            : F("Konfiguration gefunden über {0}", result.Source);

        var email = Email.Trim();
        if (result.Config.IncomingServers.FirstOrDefault(s => s.Protocol == ServerProtocol.Imap) is { } imap)
        {
            ImapHost = imap.Host;
            ImapPort = imap.Port.ToString(CultureInfo.InvariantCulture);
            ImapSecurity = imap.Security;
            Username = DiscoveryPlaceholders.Expand(imap.UsernameTemplate, email);
        }

        if (result.Config.PreferredOutgoing is { } smtp)
        {
            SmtpHost = smtp.Host;
            SmtpPort = smtp.Port.ToString(CultureInfo.InvariantCulture);
            SmtpSecurity = smtp.Security;
        }

        CalDavUrl = result.Config.CalDav?.ServerUrl.AbsoluteUri ?? string.Empty;
        CardDavUrl = result.Config.CardDav?.ServerUrl.AbsoluteUri ?? string.Empty;
    }
}

internal sealed partial class AliasRow : ObservableObject
{
    [ObservableProperty]
    public partial string Email { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string DisplayName { get; set; } = string.Empty;
}
