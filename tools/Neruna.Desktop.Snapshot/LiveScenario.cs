using Avalonia.Headless;
using System.Text;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.DependencyInjection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.VisualTree;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.Media.Imaging;
using MimeKit;
using MimeKit.Cryptography;
using MimeKit.Utils;
using Neruna.Contracts.Discovery;
using Neruna.Core;
using Neruna.Core.Accounts;
using Neruna.Core.Security;
using Neruna.Core.Contacts;
using Neruna.Desktop;
using Neruna.Desktop.Infrastructure;
using Neruna.Desktop.ViewModels;
using Neruna.Desktop.Views;

/// <summary>
/// End-to-end run against real servers (GreenMail for IMAP/SMTP, Radicale for CalDAV/CardDAV), see README "Testlabor".
/// Sets up the account through the normal setup path, syncs, opens the editors and renders each state.
/// </summary>
internal static class LiveScenario
{
    private static readonly string CertDir = Path.GetFullPath(Path.Combine("tools", "testlab", "certs"));

    /// <summary>
    /// Mail accounts from the organisation, end to end: connect, then wait while an admin sets up an account in the portal
    /// and approves this device (a browser, run alongside) – one with password, one without (the user is asked).
    /// </summary>
    /// <summary>"Serverregeln" of an IMAP account against the test lab (IMAP of GreenMail, ManageSieve of Dovecot).</summary>
    public static async Task ServerRulesAsync(string output, string host)
    {
        var dataDir = Path.Combine(Path.GetTempPath(), "neruna-rules-" + Guid.NewGuid().ToString("N"));
        await using var services = await AppServices.BuildAsync(new AppOptions(dataDir, Demo: false));
        var user = $"anna-{Guid.NewGuid():N}@example.com";
        var settings = new Neruna.Providers.Imap.ImapSettings(host, 3143, SocketSecurity.None, host, 3025, SocketSecurity.None, user);
        var connection = new ServiceConnection(Guid.NewGuid(), ServiceKind.Mail, Neruna.Core.Providers.ProviderIds.Imap, settings.ToDictionary());
        var account = new Account(Guid.NewGuid(), "Anna Muster", user, [connection]);
        await services.GetRequiredService<ICredentialStore>().SetSecretAsync(connection.Id, "pass");
        await services.GetRequiredService<IAccountStore>().SaveAccountAsync(account);
        var mail = services.GetRequiredService<Neruna.Core.Mail.MailController>();
        await mail.SyncAllAsync();
        await mail.SaveServerRulesAsync(connection,
        [
            new Neruna.Core.Mail.ServerRule(null, "Rechnungen ablegen", true,
                [new Neruna.Core.Mail.RuleCondition(Neruna.Core.Mail.RuleField.From, "rechnung@lieferant.ch")], MoveTo: "INBOX", MarkRead: true, Stop: true),
            new Neruna.Core.Mail.ServerRule(null, "Chef weiterleiten", false,
                [new Neruna.Core.Mail.RuleCondition(Neruna.Core.Mail.RuleField.Recipient, "chef@firma.ch"), new Neruna.Core.Mail.RuleCondition(Neruna.Core.Mail.RuleField.Subject, "Budget")], ForwardTo: "anna@privat.ch"),
        ]);

        var vm = services.GetRequiredService<MainWindowViewModel>();
        var window = new MainWindow { DataContext = vm, Width = 1440, Height = 900 };
        DialogWindow.Attach(vm, vm.Layout, window);
        window.Show();
        await vm.LoadLocalAsync();
        vm.NavigateCommand.Execute(Section.Settings);
        var rules = new ServerRulesViewModel(mail, account, connection);
        vm.Overlay = rules;
        await rules.LoadAsync();
        await Task.Delay(400);
        Console.WriteLine($"Rules: {string.Join(" | ", rules.Rules.Select(r => r.Name + ": " + r.Summary))} error={rules.Error}");
        await Snapshots.SaveAsync(window, output, "rules-1-list.png");
        rules.EditCommand.Execute(rules.Rules[1]);
        await Task.Delay(400);
        await Snapshots.SaveAsync(window, output, "rules-2-edit.png");
    }

    /// <summary>"Anhang entfernen" against the test lab: one, then all others, then in a message window.</summary>
    public static async Task AttachmentRemovalAsync(string output, string host)
    {
        var dataDir = Path.Combine(Path.GetTempPath(), "neruna-attachments-" + Guid.NewGuid().ToString("N"));
        await using var services = await AppServices.BuildAsync(new AppOptions(dataDir, Demo: false));
        const string user = "anna@example.com"; // the account of the test lab that may send
        var settings = new Neruna.Providers.Imap.ImapSettings(host, 3143, SocketSecurity.None, host, 3025, SocketSecurity.None, user);
        var connection = new ServiceConnection(Guid.NewGuid(), ServiceKind.Mail, Neruna.Core.Providers.ProviderIds.Imap, settings.ToDictionary());
        await services.GetRequiredService<ICredentialStore>().SetSecretAsync(connection.Id, "geheim");
        await services.GetRequiredService<IAccountStore>().SaveAccountAsync(new Account(Guid.NewGuid(), "Anna Muster", user, [connection]));
        var mail = services.GetRequiredService<Neruna.Core.Mail.MailController>();
        await mail.SyncAllAsync();
        await mail.EmptyFolderAsync(connection, (await mail.GetFoldersAsync(connection.Id)).First(f => f.Role == Neruna.Core.Mail.FolderRole.Inbox));
        foreach (var subject in new[] { "Offerte", "Protokoll" })
        {
            var body = new BodyBuilder { HtmlBody = "<html><body><p>Guten Tag</p><p>Anbei die Unterlagen.</p></body></html>", TextBody = "Guten Tag" };
            foreach (var name in new[] { "Offerte mit einem recht langen Dateinamen fuer Muster AG.pdf", "Plan.pdf", "AGB.pdf" })
            {
                body.Attachments.Add(name, new byte[40000]);
            }

            var message = new MimeMessage { Subject = subject, Body = body.ToMessageBody() };
            message.From.Add(new MailboxAddress("Anna Muster", user));
            message.To.Add(new MailboxAddress("Anna Muster", user));
            await mail.SendAsync(connection, message);
        }

        await mail.SyncAllAsync();
        var vm = services.GetRequiredService<MainWindowViewModel>();
        var window = new MainWindow { DataContext = vm, Width = 1440, Height = 900 };
        DialogWindow.Attach(vm, vm.Layout, window);
        window.Show();
        DeleteConfirmation.Owner = window;
        await vm.LoadLocalAsync();
        var page = vm.MailPage;
        page.Tree.SelectedTreeItem = page.Accounts.Single().AllFolders().First(f => f.Folder.Role == Neruna.Core.Mail.FolderRole.Inbox);
        async Task<bool> Until(Func<bool> condition)
        {
            for (var i = 0; i < 100 && !condition(); i++)
            {
                await Task.Delay(100);
            }

            return condition();
        }

        async Task AnswerAsync(string picture)
        {
            await Until(() => ChoiceDialog.Open is not null);
            await Snapshots.SaveAsync(ChoiceDialog.Open!, output, picture);
            ChoiceDialog.Open!.GetVisualDescendants().OfType<Button>().First(b => b.Content is "Entfernen").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }

        string Describe(ReadingPaneViewModel? pane) =>
            $"{pane?.Subject}: [{string.Join(", ", pane?.Attachments.Select(a => a.FileName) ?? [])}] list={page.Entries.OfType<MessageItemViewModel>().Count()} selected={page.SelectedMessage?.Summary.RemoteId} status={pane?.ExportStatus}";

        await Until(() => page.Entries.OfType<MessageItemViewModel>().Count() == 2);
        page.SelectedEntry = page.Entries.OfType<MessageItemViewModel>().First(m => m.Summary.Subject == "Offerte");
        await Until(() => page.ReadingPane?.CanRemoveSeveral == true);
        await Task.Delay(400);
        await Snapshots.SaveAsync(window, output, "attachments-1-before.png");
        Console.WriteLine(Describe(page.ReadingPane));

        var running = page.ReadingPane!.Attachments[0].RemoveFromMailCommand.ExecuteAsync(null);
        await AnswerAsync("attachments-2-question.png");
        await running;
        await Until(() => page.ReadingPane?.Attachments.Count == 2 && page.ReadingPane.CanRemoveSeveral);
        Console.WriteLine(Describe(page.ReadingPane));
        running = page.ReadingPane!.RemoveAllAttachmentsCommand.ExecuteAsync(null);
        await AnswerAsync("attachments-3-question-all.png");
        await running;
        await Until(() => page.ReadingPane is { Message: not null, HasAttachments: false });
        await Task.Delay(400);
        Console.WriteLine(Describe(page.ReadingPane));
        await Snapshots.SaveAsync(window, output, "attachments-4-after.png");

        // In a window of its own: it goes on with the new version, the list too.
        var other = page.Entries.OfType<MessageItemViewModel>().First(m => m.Summary.Subject == "Protokoll");
        MessageWindowViewModel? opened = null;
        void Opened(object? sender, RoutedEventArgs e) => opened = (sender as MessageWindow)?.DataContext as MessageWindowViewModel ?? opened;
        using (Control.LoadedEvent.AddClassHandler<MessageWindow>(Opened))
        {
            await page.OpenInWindowAsync(other);
            await Until(() => opened?.Pane?.CanRemoveSeveral == true);
        }

        running = opened!.Pane!.Attachments[1].RemoveFromMailCommand.ExecuteAsync(null);
        await AnswerAsync("attachments-5-question-window.png");
        await running;
        await Until(() => opened.Pane?.Attachments.Count == 2);
        Console.WriteLine("Window " + Describe(opened.Pane));
        await page.RefreshAfterSyncAsync();
        Console.WriteLine("After refresh " + Describe(page.ReadingPane));
    }

    /// <summary>An Outlook data file as an account: the dialog, then its folders and a message in the mail page.</summary>
    public static async Task PstAsync(string output, string file)
    {
        var dataDir = Path.Combine(Path.GetTempPath(), "neruna-pst-" + Guid.NewGuid().ToString("N"));
        await using var services = await AppServices.BuildAsync(new AppOptions(dataDir, Demo: false));
        var vm = services.GetRequiredService<MainWindowViewModel>();
        var window = new MainWindow { DataContext = vm, Width = 1440, Height = 900 };
        DialogWindow.Attach(vm, vm.Layout, window);
        window.Show();
        await vm.LoadLocalAsync();
        vm.NavigateCommand.Execute(Section.Settings);
        vm.SettingsPage.Accounts.AddPstCommand.Execute(null);
        var dialog = (PstAccountViewModel)vm.Overlay!;
        (dialog.Path, dialog.Name) = (file, "Archiv 2014");
        await Task.Delay(300);
        await Snapshots.SaveAsync(window, output, "pst-1-dialog.png");
        await dialog.ConfirmCommand.ExecuteAsync(null);
        Console.WriteLine($"Dialog: {dialog.Error ?? "ok"}");
        for (var i = 0; i < 100 && (vm.IsSyncing || vm.MailPage.Accounts.Count == 0); i++)
        {
            await Task.Delay(100);
        }

        await Task.Delay(500);
        await Snapshots.SaveAsync(window, output, "pst-2-accounts.png");
        vm.NavigateCommand.Execute(Section.Mail);
        var account = vm.MailPage.Accounts.Single();
        Console.WriteLine($"Folders: {string.Join(", ", account.AllFolders().Select(f => $"{f.Name} ({f.Folder.Role}, {f.Folder.TotalCount})"))}");
        var inbox = account.AllFolders().First(f => f.Folder.Role == Neruna.Core.Mail.FolderRole.Inbox);
        vm.MailPage.Tree.SelectedTreeItem = inbox;
        for (var i = 0; i < 50 && vm.MailPage.Entries.Count == 0; i++)
        {
            await Task.Delay(100);
        }

        vm.MailPage.SelectedEntry = vm.MailPage.Entries.OfType<MessageItemViewModel>().FirstOrDefault();
        await Task.Delay(1500);
        Console.WriteLine($"Messages: {vm.MailPage.Entries.Count}; open: {vm.MailPage.ReadingPane?.Message?.Subject}");
        await Snapshots.SaveAsync(window, output, "pst-3-mail.png");
        await vm.MailPage.DeleteCommand.ExecuteAsync(null);
        Console.WriteLine($"After delete: {vm.MailPage.Entries.Count} messages");

        // The search index: built in the background; typing searches it (here: a word of the text).
        var indexer = services.GetRequiredService<Neruna.Core.Mail.MailSearchIndexer>();
        await indexer.RunOnceAsync();
        vm.MailPage.SearchText = "automatically";
        for (var i = 0; i < 30 && !vm.MailPage.IsSearchMode; i++)
        {
            await Task.Delay(100);
        }

        await Task.Delay(300);
        Console.WriteLine($"Search: {vm.MailPage.Search.SearchInfo}; {vm.MailPage.Entries.OfType<MessageItemViewModel>().Count()} hits");
        await Snapshots.SaveAsync(window, output, "pst-4-search.png");
        vm.NavigateCommand.Execute(Section.Settings);
        vm.SettingsPage.SelectedNav = SettingsViewModel.Navigation.First(n => !n.IsHeading && n.Section == SettingsSection.Data);
        await Task.Delay(800);
        Console.WriteLine($"Index: {vm.SettingsPage.SearchIndex.StateText} {string.Join("; ", vm.SettingsPage.SearchIndex.Accounts.Select(a => a.Details))}");
        await Snapshots.SaveAsync(window, output, "pst-5-index.png");
    }

    /// <summary>Einstellungen → Cloud with two organisations (two codes of a running server): list, chat and backup choice.</summary>
    public static async Task TwoOrganisationsAsync(string output, string server, string code1, string pin1, string code2, string pin2)
    {
        var dataDir = Path.Combine(Path.GetTempPath(), "neruna-two-organisations-" + Guid.NewGuid().ToString("N"));
        await using var services = await AppServices.BuildAsync(new AppOptions(dataDir, Demo: false));
        var vm = services.GetRequiredService<MainWindowViewModel>();
        var window = new MainWindow { DataContext = vm, Width = 1440, Height = 1000 };
        DialogWindow.Attach(vm, vm.Layout, window);
        window.Show();
        await vm.LoadLocalAsync();
        var cloud = vm.SettingsPage.Cloud;
        (cloud.Server, cloud.Code, cloud.Pin, cloud.DeviceName) = (server, code1, pin1, "Anna – Laptop");
        await cloud.ConnectCommand.ExecuteAsync(null);
        Console.WriteLine($"First: {cloud.ConnectedText ?? cloud.Error}");

        vm.NavigateCommand.Execute(Section.Settings);
        vm.SettingsPage.Section = SettingsSection.Cloud;
        cloud.AddConnectionCommand.Execute(null);
        (cloud.Server, cloud.Code, cloud.Pin) = (server, code2, pin2);
        await Task.Delay(300);
        await Snapshots.SaveAsync(window, output, "cloud-two-1-adding.png");
        await cloud.ConnectCommand.ExecuteAsync(null);
        Console.WriteLine($"Second: {cloud.ConnectedText ?? cloud.Error}");
        Console.WriteLine($"Organisations: {string.Join(", ", cloud.Connections.Select(c => c.OrganizationName))}; backups: {cloud.BackupConnection?.OrganizationName}");
        await Task.Delay(500);
        await Snapshots.SaveAsync(window, output, "cloud-two-2-second.png");

        // Switching: the other organisation's backups go at once, the bar shows until this one's are there.
        for (var i = 0; i < 50 && cloud.BackupState is null; i++)
        {
            await Task.Delay(100);
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();
        cloud.Connection = cloud.Connections[0];
        Console.WriteLine($"Switched: backups shown {cloud.BackupState is not null}, busy {cloud.BackupBusy}; phones {cloud.PairedPhones.Count}, busy {cloud.PhonesBusy}, limits «{cloud.PairingLimitsText}»");
        while ((cloud.BackupState is null || cloud.PhonesBusy) && watch.Elapsed < TimeSpan.FromSeconds(30))
        {
            await Task.Delay(20);
        }

        Console.WriteLine($"Backups and phones of {cloud.Connection?.OrganizationName} after {watch.ElapsedMilliseconds} ms (vault: {cloud.BackupState?.HasVault}; {cloud.PairingLimitsText})");
        for (var i = 0; i < 30 && cloud.Profile?.Organization.Name != cloud.Connections[0].OrganizationName; i++)
        {
            await Task.Delay(200);
        }

        Console.WriteLine($"Profile after {watch.ElapsedMilliseconds} ms");

        await Task.Delay(1500);
        await Snapshots.SaveAsync(window, output, "cloud-two-3-first-selected.png");
        var signatures = await services.GetRequiredService<Neruna.Core.Mail.SignatureService>().GetAllAsync();
        Console.WriteLine($"Signatures: {string.Join(", ", signatures.Select(s => $"{s.Name} [{s.Source}]"))}");
        var chat = services.GetRequiredService<Neruna.Core.Chat.ChatController>();
        await chat.RefreshAsync();
        Console.WriteLine($"Chats: {string.Join(", ", chat.Services.Select(s => $"{s.Title}: {s.Current.Me} in {s.Current.Rooms.Count} room(s)"))}");
    }

    public static async Task CloudAccountsAsync(string output, string server, string code, string pin)
    {
        var dataDir = Path.Combine(Path.GetTempPath(), "neruna-cloud-accounts-" + Guid.NewGuid().ToString("N"));
        await using var services = await AppServices.BuildAsync(new AppOptions(dataDir, Demo: false));
        var vm = services.GetRequiredService<MainWindowViewModel>();
        var window = new MainWindow { DataContext = vm, Width = 1440, Height = 880 };
        DialogWindow.Attach(vm, vm.Layout, window);
        window.Show();
        await vm.LoadLocalAsync();
        var cloud = vm.SettingsPage.Cloud;
        (cloud.Server, cloud.Code, cloud.Pin, cloud.DeviceName) = (server, code, pin, "Anna – Laptop");
        await cloud.ConnectCommand.ExecuteAsync(null);
        Console.WriteLine($"Connected: {cloud.ConnectedText ?? cloud.Error}");
        Console.WriteLine("DEVICE READY");

        var sync = services.GetRequiredService<Neruna.Core.Cloud.CloudAccountSync>();
        for (var i = 0; i < 90 && sync.Status.Received == 0; i++)
        {
            await Task.Delay(3000);
            await cloud.RefreshCommand.ExecuteAsync(null);
        }

        Console.WriteLine($"Accounts: {cloud.AccountsText}");
        vm.NavigateCommand.Execute(Section.Settings);
        vm.SettingsPage.Section = SettingsSection.Cloud;
        await Task.Delay(500);
        await Snapshots.SaveAsync(window, output, "cloud-accounts-1-status.png");
        for (var i = 0; i < 50 && vm.Overlay is not CloudAccountPasswordViewModel; i++)
        {
            await Task.Delay(200);
        }

        if (vm.Overlay is CloudAccountPasswordViewModel prompt)
        {
            await Snapshots.SaveAsync(window, output, "cloud-accounts-2-password.png");
            prompt.Password = "geheim";
            await prompt.CompleteCommand.ExecuteAsync(null);
            Console.WriteLine($"Password: error={prompt.Error}");
        }

        for (var i = 0; i < 60 && vm.Overlay is not null; i++)
        {
            await Task.Delay(200);
        }

        await Task.Delay(3000);
        vm.SettingsPage.Section = SettingsSection.Accounts;
        await vm.SettingsPage.Accounts.ReloadAsync();
        await Snapshots.SaveAsync(window, output, "cloud-accounts-3-settings.png");
        Console.WriteLine($"Accounts here: {string.Join(", ", vm.SettingsPage.Accounts.Items.Select(a => a.Title + (a.IsFromCloud ? " (cloud)" : string.Empty)))}");
        vm.SettingsPage.Accounts.EditCommand.Execute(vm.SettingsPage.Accounts.Items[0]);
        await Task.Delay(300);
        await Snapshots.SaveAsync(window, output, "cloud-accounts-4-edit.png");
        ((AccountSetupViewModel)vm.Overlay!).CancelCommand.Execute(null);
        vm.NavigateCommand.Execute(Section.Mail);
        await Task.Delay(2000);
        await Snapshots.SaveAsync(window, output, "cloud-accounts-5-mail.png");
        window.Close();
    }

    /// <summary>
    /// Settings backup, end to end against a real server: the office computer (demo data) sets up the vault and makes a
    /// backup; a new laptop connects, unlocks with the recovery code, sees the preview and restores.
    /// </summary>
    public static async Task BackupAsync(string output, string server, string code1, string pin1, string code2, string pin2)
    {
        string recovery;
        {
            var dataDir = Path.Combine(Path.GetTempPath(), "neruna-backup-a-" + Guid.NewGuid().ToString("N"));
            await using var services = await AppServices.BuildAsync(new AppOptions(dataDir, Demo: true));
            var vm = services.GetRequiredService<MainWindowViewModel>();
            var window = new MainWindow { DataContext = vm, Width = 1440, Height = 900 };
            DialogWindow.Attach(vm, vm.Layout, window);
            window.Show();
            await vm.InitializeAsync();
            var cloud = vm.SettingsPage.Cloud;
            (cloud.Server, cloud.Code, cloud.Pin, cloud.DeviceName) = (server, code1, pin1, "Büro-PC");
            await cloud.ConnectCommand.ExecuteAsync(null);
            vm.NavigateCommand.Execute(Section.Settings);
            vm.SettingsPage.Section = SettingsSection.Cloud;
            await Task.Delay(300);
            Console.WriteLine($"A connected: {cloud.ConnectedText ?? cloud.Error}, setup={cloud.ShowVaultSetup}, error={cloud.BackupError}");
            await Snapshots.SaveAsync(window, output, "backup-1-setup.png");
            cloud.VaultPassword = cloud.VaultPasswordRepeat = "Mein Tresor 2026!";
            await cloud.SetUpVaultCommand.ExecuteAsync(null);
            recovery = cloud.RecoveryCode ?? throw new InvalidOperationException(cloud.BackupError);
            await Snapshots.SaveAsync(window, output, "backup-2-recovery.png");
            cloud.RecoveryStored = true;
            cloud.ConfirmRecoveryCodeCommand.Execute(null);
            cloud.BackupNote = "Alle Konten eingerichtet";
            await Snapshots.SaveAsync(window, output, "backup-3-note.png");
            await cloud.CreateBackupCommand.ExecuteAsync(null);
            await Snapshots.SaveAsync(window, output, "backup-4-list.png");
            Console.WriteLine($"A backup: {cloud.BackupMessage ?? cloud.BackupError}, backups={cloud.Backups.Count}");

            // A change, leaving the settings: the hint in the status bar.
            await services.GetRequiredService<Neruna.Core.ISettingsStore>().SetAsync(Neruna.Core.SettingKeys.SmimeDigest, "sha512");
            vm.NavigateCommand.Execute(Section.Mail);
            for (var i = 0; i < 30 && !vm.ShowBackupHint; i++)
            {
                await Task.Delay(100);
            }

            Console.WriteLine($"A hint: {vm.ShowBackupHint}");
            await Snapshots.SaveAsync(window, output, "backup-5-hint.png");
            window.Close();
        }

        {
            var dataDir = Path.Combine(Path.GetTempPath(), "neruna-backup-b-" + Guid.NewGuid().ToString("N"));
            await using var services = await AppServices.BuildAsync(new AppOptions(dataDir, Demo: false));
            var vm = services.GetRequiredService<MainWindowViewModel>();
            var window = new MainWindow { DataContext = vm, Width = 1440, Height = 900 };
            DialogWindow.Attach(vm, vm.Layout, window);
            window.Show();
            await vm.LoadLocalAsync();
            var cloud = vm.SettingsPage.Cloud;
            (cloud.Server, cloud.Code, cloud.Pin, cloud.DeviceName) = (server, code2, pin2, "Neuer Laptop");
            await cloud.ConnectCommand.ExecuteAsync(null);
            vm.NavigateCommand.Execute(Section.Settings);
            vm.SettingsPage.Section = SettingsSection.Cloud;
            await Task.Delay(300);
            Console.WriteLine($"B connected: {cloud.ConnectedText ?? cloud.Error}, unlock={cloud.ShowVaultUnlock}");
            await Snapshots.SaveAsync(window, output, "backup-6-unlock.png");
            cloud.UnlockSecret = recovery;
            await cloud.UnlockVaultCommand.ExecuteAsync(null);
            await cloud.PrepareRestoreCommand.ExecuteAsync(cloud.Backups[0]);
            Console.WriteLine($"B plan: {cloud.RestorePlan?.Changes.Count} changes, error={cloud.BackupError}");
            await Snapshots.SaveAsync(window, output, "backup-7-preview.png");
            await cloud.RestoreCommand.ExecuteAsync(null);
            await Task.Delay(1500);
            Console.WriteLine($"B restored: {cloud.BackupMessage ?? cloud.BackupError}, accounts={(await services.GetRequiredService<Neruna.Core.IAccountStore>().GetAccountsAsync()).Count}");
            await Snapshots.SaveAsync(window, output, "backup-8-restored.png");
            window.Close();
        }
    }

    /// <summary>
    /// Certificates from the organisation, end to end: connect, register the device key, then wait while an admin
    /// sets up the organisation key, uploads a certificate and approves this device in the portal (a browser, run
    /// alongside) – until the certificate is here.
    /// </summary>
    public static async Task CertificatesAsync(string output, string server, string code, string pin)
    {
        var dataDir = Path.Combine(Path.GetTempPath(), "neruna-certificates-" + Guid.NewGuid().ToString("N"));
        await using var services = await AppServices.BuildAsync(new AppOptions(dataDir, Demo: true));
        var vm = services.GetRequiredService<MainWindowViewModel>();
        var window = new MainWindow { DataContext = vm, Width = 1440, Height = 880 };
        DialogWindow.Attach(vm, vm.Layout, window);
        window.Show();
        await vm.InitializeAsync();

        var cloud = vm.SettingsPage.Cloud;
        cloud.Server = server;
        cloud.Code = code;
        cloud.Pin = pin;
        cloud.DeviceName = "Anna – Notebook";
        await cloud.ConnectCommand.ExecuteAsync(null);
        vm.NavigateCommand.Execute(Section.Settings);
        vm.SettingsPage.Section = SettingsSection.Cloud;
        Console.WriteLine($"Connected: {cloud.ConnectedText ?? cloud.Error}");
        Console.WriteLine($"Status: {cloud.CertificatesText}");
        await Snapshots.SaveAsync(window, output, "certificates-waiting.png");
        Console.WriteLine("DEVICE READY");

        var sync = services.GetRequiredService<Neruna.Core.Cloud.CloudCertificateSync>();
        var manager = services.GetRequiredService<Neruna.Core.Security.CertificateManager>();
        for (var i = 0; i < 120 && sync.StatusOf(cloud.Connection!.Id).Received == 0; i++)
        {
            await Task.Delay(2000);
            try
            {
                await sync.SyncAsync();
            }
            catch (Exception ex) when (ex is Neruna.Core.Cloud.CloudException or HttpRequestException)
            {
                Console.WriteLine("Sync: " + ex.Message);
            }
        }

        cloud.UpdateCertificateStatus();
        var own = (await manager.GetAllAsync()).Where(c => c.Source == Neruna.Core.Security.CertificateSource.Cloud).ToList();
        Console.WriteLine($"Status: {cloud.CertificatesText}");
        Console.WriteLine($"Cloud certificates: {string.Join("; ", own.Select(c => $"{string.Join(",", c.EmailAddresses)} key={c.HasPrivateKey}"))}");
        await Snapshots.SaveAsync(window, output, "certificates-cloud-status.png");
        vm.SettingsPage.Section = SettingsSection.Certificates;
        await vm.SettingsPage.Certificates.ReloadAsync();
        await Task.Delay(300);
        await Snapshots.SaveAsync(window, output, "certificates-received.png");
        window.Close();
    }

    /// <summary>
    /// First start: no account yet, the setup dialog creates one (as a user would) – afterwards the mail page must show
    /// folders and messages without a restart.
    /// </summary>
    public static async Task FirstStartAsync(string output, string mailHost)
    {
        await SeedMailAsync(mailHost);
        var dataDir = Path.Combine(Path.GetTempPath(), "neruna-first-" + Guid.NewGuid().ToString("N"));
        await using var services = await AppServices.BuildAsync(new AppOptions(dataDir, Demo: false));
        var vm = services.GetRequiredService<MainWindowViewModel>();
        var window = new MainWindow { DataContext = vm, Width = 1440, Height = 880 };
        DialogWindow.Attach(vm, vm.Layout, window);
        window.Show();
        await vm.InitializeAsync();

        var setup = (AccountSetupViewModel)vm.Overlay!;
        setup.ChooseImapCommand.Execute(null);
        setup.DisplayName = "Anna Muster";
        setup.Email = "anna@example.com";
        setup.Password = "geheim";
        setup.ShowServerSettings = true;
        setup.ImapHost = mailHost;
        setup.ImapPort = "3143";
        setup.ImapSecurity = SocketSecurity.None;
        setup.SmtpHost = mailHost;
        setup.SmtpPort = "3025";
        setup.SmtpSecurity = SocketSecurity.None;
        setup.Username = "anna@example.com";
        await setup.CreateCommand.ExecuteAsync(null);
        for (var i = 0; i < 100 && (vm.Overlay is not null || vm.IsSyncing || vm.MailPage.Accounts.Count == 0); i++)
        {
            await Task.Delay(100);
        }

        await Task.Delay(500);
        Console.WriteLine($"First start: overlay={vm.Overlay?.GetType().Name ?? "none"}, error={setup.Error}, accounts={vm.MailPage.Accounts.Count}, " +
                          $"folders={vm.MailPage.Accounts.SelectMany(a => a.AllFolders()).Count()}, current={vm.MailPage.CurrentFolder?.Folder.Name ?? "none"}, " +
                          $"messages={vm.MailPage.Entries.OfType<MessageItemViewModel>().Count()}, status={vm.StatusText}");
        await Snapshots.SaveAsync(window, output, "first-start.png");

        // Einstellungen → Konten → Bearbeiten: the stored servers prefilled, a label for the folder tree.
        vm.NavigateCommand.Execute(Section.Settings);
        vm.SettingsPage.Section = SettingsSection.Accounts;
        await vm.SettingsPage.Accounts.ReloadAsync();
        vm.SettingsPage.Accounts.EditCommand.Execute(vm.SettingsPage.Accounts.Items[0]);
        await Task.Delay(300);
        var edit = (AccountSetupViewModel)vm.Overlay!;
        await Snapshots.SaveAsync(window, output, "account-edit.png");
        edit.Label = "Privat";
        await edit.CreateCommand.ExecuteAsync(null);
        for (var i = 0; i < 100 && vm.Overlay is not null; i++)
        {
            await Task.Delay(100);
        }

        await Task.Delay(500);
        Console.WriteLine($"Edited: error={edit.Error}, tree={vm.MailPage.Accounts.FirstOrDefault()?.Title}, accounts={vm.SettingsPage.Accounts.Items.FirstOrDefault()?.Title}");
        await Snapshots.SaveAsync(window, output, "account-edited.png");
        vm.NavigateCommand.Execute(Section.Mail);
        await Task.Delay(300);
        await Snapshots.SaveAsync(window, output, "account-label-tree.png");

        // Favoriten: the inbox and "Projekte" on top; right-click on the account → "Ordner abonnieren …".
        var mailPage = vm.MailPage;
        foreach (var folder in mailPage.Accounts[0].AllFolders().Where(f => f.Folder.Role == Neruna.Core.Mail.FolderRole.Inbox || f.Name == "Projekte"))
        {
            await mailPage.Tree.AddFavoriteCommand.ExecuteAsync(folder);
        }

        await Task.Delay(300);
        Console.WriteLine($"Favourites: {string.Join(", ", mailPage.Tree.Favorites.Items.Select(f => f.Name + "/" + f.AccountTitle))}, roots={mailPage.Tree.TreeRoots.Count}");
        mailPage.Tree.SelectedTreeItem = mailPage.Tree.Favorites.Items[^1];
        await Task.Delay(800);
        Console.WriteLine($"Opened from favourites: {mailPage.CurrentFolder?.Name}");
        await Snapshots.SaveAsync(window, output, "favorites.png");
        mailPage.Tree.SubscribeFoldersCommand.Execute(mailPage.Accounts[0]);
        for (var i = 0; i < 50 && (vm.Overlay as FolderSubscriptionsViewModel)?.IsBusy != false; i++)
        {
            await Task.Delay(100);
        }

        Console.WriteLine($"Subscriptions: {string.Join(", ", ((FolderSubscriptionsViewModel)vm.Overlay!).Folders.Select(f => f.Name + (f.IsSubscribed ? "+" : "-")))}");
        await Snapshots.SaveAsync(window, output, "folder-subscriptions.png");
        ((FolderSubscriptionsViewModel)vm.Overlay!).CancelCommand.Execute(null);
        window.Close();
    }

    public static async Task RunAsync(string output, string mailHost, Uri davUrl)
    {
        var user = "anna@example.com";
        await SeedDavAsync(davUrl, user);
        await EnsureFolderAsync(mailHost, "Projekte");
        await EnsureFolderAsync(mailHost, "Trash");
        await EnsureFolderAsync(mailHost, "Sent"); // sent mail is kept there ("Als Entwurf öffnen")
        await SeedSentAsync(mailHost);
        await SeedMailAsync(mailHost);
        await SeedRichMailAsync(mailHost);

        var dataDir = Path.Combine(Path.GetTempPath(), "neruna-live-" + Guid.NewGuid().ToString("N"));
        await using var services = await AppServices.BuildAsync(new AppOptions(dataDir, Demo: false));

        var setup = services.GetRequiredService<AccountSetupService>();
        var config = new MailProviderConfig(
            "example.com",
            null,
            [new MailServerSettings(ServerProtocol.Imap, mailHost, 3143, SocketSecurity.None, AuthScheme.PasswordCleartext, user)],
            [new MailServerSettings(ServerProtocol.Smtp, mailHost, 3025, SocketSecurity.None, AuthScheme.PasswordCleartext, user)],
            [new DavServerSettings(ServerProtocol.CalDav, davUrl, user), new DavServerSettings(ServerProtocol.CardDav, davUrl, user)]);
        var account = setup.BuildAccount("Anna Muster", user, config);
        Console.WriteLine($"Connections: {string.Join(", ", account.Connections.Select(c => c.ProviderId))}");
        await setup.CreateAsync(account, "geheim");

        // A second mail account (Lea) to test moving messages between accounts.
        var leaConfig = new MailProviderConfig(
            "example.com",
            null,
            [new MailServerSettings(ServerProtocol.Imap, mailHost, 3143, SocketSecurity.None, AuthScheme.PasswordCleartext, "lea@example.com")],
            [new MailServerSettings(ServerProtocol.Smtp, mailHost, 3025, SocketSecurity.None, AuthScheme.PasswordCleartext, "lea@example.com")],
            []);
        await setup.CreateAsync(setup.BuildAccount("Lea Keller", "lea@example.com", leaConfig), "geheim");

        // Anna's S/MIME setup: own certificate, an expired old one, the lab CA and Lea's public certificate.
        var certificates = services.GetRequiredService<CertificatesViewModel>();
        await certificates.ImportDataAsync("anna.p12", await File.ReadAllBytesAsync(Path.Combine(CertDir, "anna.p12")), "geheim");
        await certificates.ImportDataAsync("expired.p12", await File.ReadAllBytesAsync(Path.Combine(CertDir, "expired.p12")), "geheim");
        await certificates.ImportDataAsync("testlab-ca.crt", await File.ReadAllBytesAsync(Path.Combine(CertDir, "testlab-ca.crt")), null);
        await certificates.ImportDataAsync("lea.crt", LeaCertificate().Export(System.Security.Cryptography.X509Certificates.X509ContentType.Cert), null);

        // New mails open in their own window by default; the scenario works in the reading pane.
        await services.GetRequiredService<Neruna.Core.ISettingsStore>().SetAsync(Neruna.Core.SettingKeys.ComposeNewInWindow, "false");
        var vm = services.GetRequiredService<MainWindowViewModel>();
        var window = new MainWindow { DataContext = vm, Width = 1440, Height = 880 };
        DialogWindow.Attach(vm, vm.Layout, window);
        window.Show();
        // How long the UI thread is blocked at a stretch while the first sync runs (a timer ticks every 20 ms).
        var lastTick = System.Diagnostics.Stopwatch.StartNew();
        var longestPause = TimeSpan.Zero;
        var started = System.Diagnostics.Stopwatch.StartNew();
        var probe = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        probe.Tick += (_, _) =>
        {
            longestPause = lastTick.Elapsed > longestPause ? lastTick.Elapsed : longestPause;
            lastTick.Restart();
        };
        probe.Start();
        started.Restart();
        await vm.InitializeAsync();
        probe.Stop();
        Console.WriteLine($"Start-up sync: {started.ElapsedMilliseconds} ms, longest UI pause {longestPause.TotalMilliseconds:0} ms");
        Console.WriteLine("Status: " + vm.StatusText);

        vm.MailPage.SelectedEntry = vm.MailPage.Entries.OfType<MessageItemViewModel>().First(m => m.HasAttachments);
        await WaitAsync(() => vm.MailPage.ReadingPane?.Message is not null && vm.MailPage.SelectedMessage?.IsUnread == false);
        Console.WriteLine($"Opened message marked read: {vm.MailPage.SelectedMessage?.IsUnread == false}, inbox unread: {vm.MailPage.CurrentFolder?.UnreadCount}");
        await Snapshots.SaveAsync(window, output, "live-mail.png");

        await OpenAsync(vm, "Newsletter mit Logo");
        Console.WriteLine($"Newsletter: blocked remote={vm.MailPage.ReadingPane?.HasBlockedRemoteContent}, attachments={vm.MailPage.ReadingPane?.Attachments.Count}");
        await Snapshots.SaveAsync(window, output, "live-html.png");

        // Drag & drop: the newsletter from the list onto the folder "Projekte" (events as the UI raises them).
        {
            var dragged = vm.MailPage.SelectedMessage!;
            var target = window.GetVisualDescendants().OfType<TreeViewItem>().First(t => t.DataContext is MailFolderNode { Folder.Name: "Projekte" });
            var inbox = window.GetVisualDescendants().OfType<TreeViewItem>().First(t => t.DataContext is MailFolderNode { Folder.Role: Neruna.Core.Mail.FolderRole.Inbox });
            var data = new DataTransfer();
            data.Add(DataTransferItem.Create(MailView.MessageFormat, new[] { dragged }));
            DragEventArgs Raise(RoutedEvent<DragEventArgs> routed, TreeViewItem item)
            {
                var label = item.GetVisualDescendants().OfType<TextBlock>().First();
                var args = new DragEventArgs(routed, data, label, new Point(4, 4), KeyModifiers.None);
                label.RaiseEvent(args);
                return args;
            }

            var overInbox = Raise(DragDrop.DragOverEvent, inbox);
            Console.WriteLine($"Drag over own folder: effect={overInbox.DragEffects}");
            var over = Raise(DragDrop.DragOverEvent, target);
            Console.WriteLine($"Drag over 'Projekte': effect={over.DragEffects}, highlighted={target.Classes.Contains("drop-target")}");
            await Snapshots.SaveAsync(window, output, "live-drag.png");
            Raise(DragDrop.DropEvent, target);
            await WaitAsync(() => vm.MailPage.Entries.OfType<MessageItemViewModel>().All(m => m.Subject != dragged.Subject || m != dragged));
            await Task.Delay(500);
            using var imap = new MailKit.Net.Imap.ImapClient();
            await imap.ConnectAsync(mailHost, 3143, SecureSocketOptions.None);
            await imap.AuthenticateAsync("anna@example.com", "geheim");
            var projects = await imap.GetFolderAsync("Projekte");
            await projects.OpenAsync(MailKit.FolderAccess.ReadOnly);
            var onServer = await projects.SearchAsync(MailKit.Search.SearchQuery.SubjectContains(dragged.Subject));
            Console.WriteLine($"Dropped: still in list={vm.MailPage.Entries.Contains(dragged)}, in 'Projekte' on server={onServer.Count > 0}, folder unread={((MailFolderNode)target.DataContext!).UnreadCount}, status={vm.StatusText}");
            await imap.DisconnectAsync(true);
        }

        // Multi-selection (as Ctrl-click does) and drag & drop into another account: Anna's two mails into Lea's inbox.
        {
            var list = window.GetVisualDescendants().OfType<ListBox>().First(l => l.Name == "MessageList");
            var picks = PickSubjects
                .Select(subject => vm.MailPage.Entries.OfType<MessageItemViewModel>().First(m => m.Subject == subject))
                .ToArray();
            list.SelectedItems!.Clear();
            foreach (var pick in picks)
            {
                list.SelectedItems.Add(pick);
            }

            Dispatcher.UIThread.RunJobs();
            Console.WriteLine($"Selection: {vm.MailPage.SelectionText}, view model has {vm.MailPage.SelectedMessages.Count}");
            await Snapshots.SaveAsync(window, output, "live-multiselect.png");

            var leaInbox = window.GetVisualDescendants().OfType<TreeViewItem>()
                .First(t => t.DataContext is MailFolderNode { Folder.Role: Neruna.Core.Mail.FolderRole.Inbox } node && node.Account.Account.EmailAddress == "lea@example.com");
            var label = leaInbox.GetVisualDescendants().OfType<TextBlock>().First();
            var data = new DataTransfer();
            data.Add(DataTransferItem.Create(MailView.MessageFormat, picks));
            var over = new DragEventArgs(DragDrop.DragOverEvent, data, label, new Point(4, 4), KeyModifiers.None);
            label.RaiseEvent(over);
            Console.WriteLine($"Drag 2 mails over Lea's inbox: effect={over.DragEffects}");
            label.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, data, label, new Point(4, 4), KeyModifiers.None));
            await WaitAsync(() => vm.StatusText?.Contains("verschoben", StringComparison.Ordinal) == true && !vm.StatusText.Contains('…', StringComparison.Ordinal));

            using var imap = new MailKit.Net.Imap.ImapClient();
            await imap.ConnectAsync(mailHost, 3143, SecureSocketOptions.None);
            await imap.AuthenticateAsync("lea@example.com", "geheim");
            await imap.Inbox.OpenAsync(MailKit.FolderAccess.ReadOnly);
            var found = 0;
            foreach (var pick in picks)
            {
                found += (await imap.Inbox.SearchAsync(MailKit.Search.SearchQuery.SubjectContains(pick.Subject))).Count > 0 ? 1 : 0;
            }

            Console.WriteLine($"Cross-account: {found}/2 in Lea's inbox on server, left in Anna's list: {picks.Count(vm.MailPage.Entries.Contains)}, status={vm.StatusText}");
            await imap.DisconnectAsync(true);
        }

        await OpenAsync(vm, "Vertrag zur Unterschrift");
        Console.WriteLine("Inline PDF attachments: " + string.Join(", ", vm.MailPage.ReadingPane!.Attachments.Select(a => a.FileName)));
        await Snapshots.SaveAsync(window, output, "live-inline-pdf.png");

        await OpenAsync(vm, "Vertraulich: Konditionen 2027");
        Console.WriteLine($"S/MIME: {vm.MailPage.ReadingPane?.SecurityLevel} – {vm.MailPage.ReadingPane?.SecurityText}");
        await Snapshots.SaveAsync(window, output, "live-smime.png");

        await OpenAsync(vm, "Signierte Rückmeldung");
        Console.WriteLine($"Signed only: {vm.MailPage.ReadingPane?.SecurityLevel} – {vm.MailPage.ReadingPane?.SecurityText}");

        await vm.MailPage.ReplyCommand.ExecuteAsync(null);
        await WaitAsync(() => vm.MailPage.Compose?.CanSign == true);
        Console.WriteLine($"Compose: can sign={vm.MailPage.Compose?.CanSign}");
        await WaitAsync(() => vm.MailPage.Compose?.Encrypt == true);
        Console.WriteLine($"Automatic: sign={vm.MailPage.Compose!.Sign}, encrypt={vm.MailPage.Compose.Encrypt} ({vm.MailPage.Compose.EncryptHint})");
        var to = vm.MailPage.Compose.To;
        vm.MailPage.Compose.To = to + ", unbekannt@example.org";
        await WaitAsync(() => vm.MailPage.Compose?.Encrypt == false);
        Console.WriteLine($"Unknown recipient added: encrypt={vm.MailPage.Compose.Encrypt} ({vm.MailPage.Compose.EncryptHint})");
        vm.MailPage.Compose.To = to;
        await WaitAsync(() => vm.MailPage.Compose?.Encrypt == true);
        await Snapshots.SaveAsync(window, output, "live-compose-smime.png");

        // Send a signed + encrypted reply to Lea through the real SMTP server and read the copy in "Sent"... via Lea's view: just send.
        var compose = vm.MailPage.Compose!;
        compose.Sign = true;

        // Encryption switched on by hand stays on when a recipient without certificate joins; sending then asks.
        compose.Encrypt = false;
        compose.Encrypt = true;
        compose.To = to + ", unbekannt@example.org";
        await WaitAsync(() => compose.EncryptHint.Contains("unbekannt@example.org", StringComparison.Ordinal));
        await compose.SendCommand.ExecuteAsync(null);
        Console.WriteLine($"Chosen encryption, unknown recipient: encrypt={compose.Encrypt}, asked={compose.IsAskingUnencrypted}, closed={vm.MailPage.Compose is null} ({compose.EncryptHint})");
        await Snapshots.SaveAsync(window, output, "live-compose-unencrypted-question.png");
        compose.KeepEncryptedCommand.Execute(null);
        compose.To = to;
        Console.WriteLine($"After 'Abbrechen und Empfänger anpassen': asked={compose.IsAskingUnencrypted}, encrypt={compose.Encrypt}");

        await compose.SendCommand.ExecuteAsync(null);
        Console.WriteLine("Signed+encrypted reply sent: " + (compose.Error ?? "ok"));
        vm.MailPage.Compose = null;

        await vm.MailPage.ReplyAllCommand.ExecuteAsync(null);
        await Snapshots.SaveAsync(window, output, "live-reply.png");
        vm.MailPage.Compose = null;

        await CheckDraftsAsync(vm, window, output, mailHost, user);
        await CheckCloseWithDraftAsync(vm, mailHost, user);
        await CheckPushAsync(vm, window, output, mailHost, user, services.GetRequiredService<NotificationService>());
        await CheckInvitationAsync(vm, window, output, mailHost, user, services);
        await CheckSearchAsync(vm, window, output, mailHost, user);
        await CheckUndoAsync(vm, mailHost, user);
        await CheckCopyAsync(vm, window, output, mailHost, user);
        await CheckOpenAsDraftAsync(vm, window, output, user);

        vm.NavigateCommand.Execute(Section.Calendar);
        await Snapshots.SaveAsync(window, output, "live-calendar.png");

        // "Kalender verwalten": choose once, then a calendar subscribed later on the server is offered as new.
        await RemoveServerCalendarAsync(davUrl, user, "abo-ferien/");
        await ChooseCalendarsAsync(vm, _ => true);
        await AddServerCalendarAsync(davUrl, user, "abo-ferien/", "Abo: Ferienplan Lea");
        vm.CalendarPage.ManageCommand.Execute(null);
        var selection = vm.Dialogs.OfType<CalendarSelectionViewModel>().Single();
        await WaitAsync(() => !selection.IsBusy);
        Console.WriteLine("Calendar selection: " + string.Join(", ", selection.Sources.SelectMany(s => s.Calendars).Select(c => $"{c.Name}{(c.IsSelected ? " [x]" : " [ ]")}{(c.IsNew ? " neu" : "")}")));
        await Snapshots.SaveDialogAsync(selection, output, "live-calendar-selection.png");
        foreach (var item in selection.Sources.SelectMany(s => s.Calendars).Where(c => c.IsNew))
        {
            item.IsSelected = true;
        }

        await selection.ApplyCommand.ExecuteAsync(null);
        Console.WriteLine("Calendars after choosing: " + string.Join(", ", vm.CalendarPage.Calendars.Select(c => c.Info.Name)));

        // Opened to read first, then "Bearbeiten".
        var firstEvent = vm.CalendarPage.Days.SelectMany(d => d.Events).First();
        await vm.CalendarPage.EditEventCommand.ExecuteAsync(firstEvent);
        await vm.Dialogs.OfType<EventDetailsViewModel>().Single().EditCommand.ExecuteAsync(null);
        await WaitAsync(() => vm.Dialogs.OfType<EventEditorViewModel>().Any());
        await Snapshots.SaveDialogAsync(vm.Dialogs[^1], output, "live-event-editor.png");

        // Save a change through the UI's view model and verify it landed on the server.
        var editor = vm.Dialogs.OfType<EventEditorViewModel>().Last();
        editor.Title += " (geändert)";
        await editor.SaveCommand.ExecuteAsync(null);
        Console.WriteLine("Event saved: " + (editor.Error ?? "ok"));

        vm.NavigateCommand.Execute(Section.Contacts);
        await Snapshots.SaveAsync(window, output, "live-contacts.png");
        await vm.ContactsPage.EditCommand.ExecuteAsync(null);
        await Snapshots.SaveAsync(window, output, "live-contact-editor.png");
        ((ContactEditorViewModel)vm.Overlay!).CancelCommand.Execute(null);

        // Contact picture: any image becomes a 256×256 JPEG in the vCard.
        var picturePath = Path.Combine(Path.GetTempPath(), "neruna-live-portrait.png");
        using (var surface = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo(640, 480)))
        {
            surface.Canvas.Clear(new SkiaSharp.SKColor(90, 140, 200));
            surface.Canvas.DrawCircle(320, 200, 110, new SkiaSharp.SKPaint { Color = new SkiaSharp.SKColor(240, 205, 175) });
            using var png = surface.Snapshot().Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            await File.WriteAllBytesAsync(picturePath, png.ToArray());
        }

        var avatar = AvatarImage.FromFile(picturePath)!;
        var contacts = services.GetRequiredService<ContactController>();
        var leaEntry = (await contacts.SearchAsync("Lea")).First(e => !e.Card.IsGroup);
        var leaStored = await contacts.GetContactAsync(leaEntry.AddressBook, leaEntry.RemoteId);
        await contacts.SaveContactAsync(leaEntry.AddressBook,
            ContactDraft.FromVCard(leaStored!.VCardData) with { Photo = new ContactPhoto(avatar, "image/jpeg"), ReplacePhoto = true },
            (leaEntry.AddressBook, leaEntry.RemoteId));
        Console.WriteLine($"Contact photo saved: {avatar.Length} bytes JPEG, read back: {(await contacts.SearchAsync("Lea")).First(e => !e.Card.IsGroup).Card.Photo?.Data.Length} bytes");

        // Distribution list through the editor: two contacts and an external address.
        await vm.ContactsPage.ReloadAsync();
        vm.ContactsPage.NewGroupCommand.Execute(null);
        var groupEditor = (GroupEditorViewModel)vm.Overlay!;
        groupEditor.Name = "Live-Verteiler";
        groupEditor.SearchText = "Lea";
        groupEditor.AddContactCommand.Execute(groupEditor.Available.First());
        Console.WriteLine($"After adding Lea: same contact still offered={groupEditor.Available.Any(c => groupEditor.Members.Any(m => m.ContactUid == c.Entry.Card.MemberUid))}");
        groupEditor.SearchText = "Marco";
        groupEditor.AddContactCommand.Execute(groupEditor.Available.First());
        groupEditor.SearchText = string.Empty;
        groupEditor.ExternalAddress = "gast@example.org";
        groupEditor.AddExternalCommand.Execute(null);
        await Snapshots.SaveAsync(window, output, "live-group-editor.png");
        await groupEditor.SaveCommand.ExecuteAsync(null);
        Console.WriteLine("Group saved: " + (groupEditor.Error ?? "ok"));
        await vm.ContactsPage.ReloadAsync();
        vm.ContactsPage.Selected = vm.ContactsPage.Items.First(i => i.Name == "Live-Verteiler");
        await Task.Delay(300);
        await Snapshots.SaveAsync(window, output, "live-group.png");
        await vm.ContactsPage.WriteMailCommand.ExecuteAsync(null);
        await WaitAsync(() => vm.MailPage.Compose is not null);
        Console.WriteLine("Mail to group: " + vm.MailPage.Compose?.To);
        vm.MailPage.Compose = null;
        var created = await contacts.SearchAsync("Live-Verteiler");
        foreach (var group in created)
        {
            await contacts.DeleteContactAsync(group.AddressBook, group.RemoteId);
        }

        vm.NavigateCommand.Execute(Section.Contacts);

        vm.NavigateCommand.Execute(Section.Settings);
        await Snapshots.SaveAsync(window, output, "live-accounts.png");
        await vm.SettingsPage.ReloadAsync();
        vm.SettingsPage.Section = SettingsSection.Certificates;
        Console.WriteLine($"Certificates: own={vm.SettingsPage.Certificates.Own.Count}, contacts={vm.SettingsPage.Certificates.Contacts.Count} ({string.Join(", ", vm.SettingsPage.Certificates.Contacts.Select(c => c.Emails))}), CAs={vm.SettingsPage.Certificates.Authorities.Count}");
        await Snapshots.SaveAsync(window, output, "live-certificates.png");
        vm.SettingsPage.Section = SettingsSection.Accounts;

        vm.ShowAccountSetupCommand.Execute(null);
        await Snapshots.SaveAsync(window, output, "live-account-setup.png");

        window.Close();
        Directory.Delete(dataDir, recursive: true);
    }

    private static async Task OpenAsync(MainWindowViewModel vm, string subject)
    {
        vm.NavigateCommand.Execute(Section.Mail);
        vm.MailPage.SelectedEntry = vm.MailPage.Entries.OfType<MessageItemViewModel>().First(m => m.Subject == subject);
        await WaitAsync(() => vm.MailPage.ReadingPane?.Message is not null);
        await Task.Delay(300);
    }

    // Loading older mail (page size 5 instead of 500), quick search on the server (a word only in the text), and the
    // advanced search across all folders by sender – then flagging a hit that lies in another folder.
    private static async Task CheckSearchAsync(MainWindowViewModel vm, MainWindow window, string output, string mailHost, string user)
    {
        vm.NavigateCommand.Execute(Section.Mail);
        var inbox = vm.MailPage.Accounts.SelectMany(a => a.AllFolders())
            .First(f => f.Folder.Role == Neruna.Core.Mail.FolderRole.Inbox && f.Account.Account.EmailAddress == user);
        MailViewModel.PageSize = 5;
        vm.MailPage.Tree.SelectedTreeItem = vm.MailPage.Accounts.SelectMany(a => a.AllFolders()).First(f => f != inbox);
        await WaitAsync(() => vm.MailPage.CurrentFolder != inbox);
        vm.MailPage.Tree.SelectedTreeItem = inbox;
        await WaitAsync(() => vm.MailPage.CurrentFolder == inbox && vm.MailPage.LoadedText is not null);
        Console.WriteLine($"Paging: {vm.MailPage.LoadedText}, more={vm.MailPage.HasMore}");
        await vm.MailPage.LoadMoreCommand.ExecuteAsync(null);
        Console.WriteLine($"After 'Weitere laden': {vm.MailPage.LoadedText}, shown={vm.MailPage.Entries.OfType<MessageItemViewModel>().Count()}");
        MailViewModel.PageSize = 500;

        // A word that is only in the text of a message (not subject or preview of the loaded ones).
        var word = "Frage zum Vertrag";
        vm.MailPage.SearchText = word;
        Console.WriteLine($"Quick search (loaded only): {vm.MailPage.Entries.OfType<MessageItemViewModel>().Count()} hits, server hint={vm.MailPage.ShowServerSearchHint}");
        await vm.MailPage.Search.SearchServerCommand.ExecuteAsync(null);
        Console.WriteLine($"Server search '{word}': {vm.MailPage.Search.SearchInfo} | {string.Join(", ", vm.MailPage.Entries.OfType<MessageItemViewModel>().Select(m => m.Subject).Take(3))} | search box: '{vm.MailPage.SearchText}'");

        // Advanced: from Marco, all folders of Anna's account.
        await Snapshots.ClickAdvancedSearchAsync(window);
        Console.WriteLine($"Advanced search open after a click on the button: {vm.MailPage.Search.IsAdvancedSearchOpen}");
        vm.MailPage.Search.SearchBody = string.Empty;
        vm.MailPage.Search.SearchFrom = "marco@example.com";
        vm.MailPage.Search.SearchScopeChoice = vm.MailPage.Search.SearchScopes.First(s => s.IsAccount && s.Account.Account.EmailAddress == user);
        await vm.MailPage.Search.RunSearchCommand.ExecuteAsync(null);
        var hits = vm.MailPage.Entries.OfType<MessageItemViewModel>().ToList();
        Console.WriteLine($"Advanced search: {vm.MailPage.ListTitle} – {vm.MailPage.Search.SearchInfo}; folders: {string.Join(", ", hits.Select(h => h.FolderText).Distinct())}");
        await Snapshots.SaveAsync(window, output, "live-search.png");

        // An action on a hit from another folder than the open one goes to that folder.
        if (hits.FirstOrDefault(h => h.Folder != inbox) is { } elsewhere)
        {
            vm.MailPage.SelectedEntry = elsewhere;
            await WaitAsync(() => vm.MailPage.ReadingPane?.Message is not null);
            var wasFlagged = elsewhere.IsFlagged;
            await vm.MailPage.ToggleFlagCommand.ExecuteAsync(null);
            using var imap = new MailKit.Net.Imap.ImapClient();
            await imap.ConnectAsync(mailHost, 3143, SecureSocketOptions.None);
            await imap.AuthenticateAsync(user, "geheim");
            var folder = await imap.GetFolderAsync(elsewhere.Folder!.Folder.RemoteId);
            await folder.OpenAsync(MailKit.FolderAccess.ReadOnly);
            var summary = (await folder.FetchAsync(new List<MailKit.UniqueId> { new(uint.Parse(elsewhere.Summary.RemoteId, System.Globalization.CultureInfo.InvariantCulture)) }, new MailKit.FetchRequest(MailKit.MessageSummaryItems.Flags))).Single();
            Console.WriteLine($"Flag on hit in '{elsewhere.FolderText}': {wasFlagged} → {summary.Flags?.HasFlag(MailKit.MessageFlags.Flagged)} on the server");
            await imap.DisconnectAsync(true);
        }

        await vm.MailPage.CloseSearchCommand.ExecuteAsync(null);
        Console.WriteLine($"Search closed: back in {vm.MailPage.ListTitle}, {vm.MailPage.Entries.OfType<MessageItemViewModel>().Count()} messages");
    }

    // Ctrl+Z: deleting into the trash and moving to "Projekte" are undone – checked on the IMAP server itself.
    private static async Task CheckUndoAsync(MainWindowViewModel vm, string mailHost, string user)
    {
        vm.NavigateCommand.Execute(Section.Mail);
        var inbox = vm.MailPage.Accounts.SelectMany(a => a.AllFolders())
            .First(f => f.Folder.Role == Neruna.Core.Mail.FolderRole.Inbox && f.Account.Account.EmailAddress == user);
        var projects = inbox.Account.AllFolders().First(f => f.Folder.RemoteId == "Projekte");
        vm.MailPage.Tree.SelectedTreeItem = inbox;
        await WaitAsync(() => vm.MailPage.CurrentFolder == inbox && vm.MailPage.Entries.OfType<MessageItemViewModel>().Any());

        async Task<string> ServerAsync()
        {
            using var imap = new MailKit.Net.Imap.ImapClient();
            await imap.ConnectAsync(mailHost, 3143, SecureSocketOptions.None);
            await imap.AuthenticateAsync(user, "geheim");
            var counts = new List<string>();
            foreach (var name in new[] { "INBOX", "Trash", "Projekte" })
            {
                var folder = await imap.GetFolderAsync(name);
                await folder.OpenAsync(MailKit.FolderAccess.ReadOnly);
                counts.Add($"{name}={folder.Count}");
            }

            await imap.DisconnectAsync(true);
            return string.Join(" ", counts);
        }

        var before = await ServerAsync();
        var message = vm.MailPage.Entries.OfType<MessageItemViewModel>().First();
        vm.MailPage.SelectedEntry = message;
        await vm.MailPage.DeleteCommand.ExecuteAsync(null);
        var deleted = await ServerAsync();
        await vm.MailPage.UndoCommand.ExecuteAsync(null);
        Console.WriteLine($"Undo delete '{message.Subject}': {before} → {deleted} → {await ServerAsync()}; back in the list: "
            + vm.MailPage.Entries.OfType<MessageItemViewModel>().Any(m => m.Subject == message.Subject));

        var two = vm.MailPage.Entries.OfType<MessageItemViewModel>().Take(2).ToList();
        await vm.MailPage.MoveToFolderAsync(two, projects);
        var moved = await ServerAsync();
        await vm.MailPage.UndoCommand.ExecuteAsync(null);
        Console.WriteLine($"Undo move of {two.Count} to Projekte: {moved} → {await ServerAsync()}");
        await vm.MailPage.UndoCommand.ExecuteAsync(null);
        Console.WriteLine("Second Ctrl+Z: nothing left to undo (status only)");
    }

    // "Als Entwurf öffnen" on a sent mail: a new draft with the same recipients, subject and text.
    private static async Task CheckOpenAsDraftAsync(MainWindowViewModel vm, MainWindow window, string output, string user)
    {
        var sent = vm.MailPage.Accounts.SelectMany(a => a.AllFolders())
            .First(f => f.Folder.Role == Neruna.Core.Mail.FolderRole.Sent && f.Account.Account.EmailAddress == user);
        vm.MailPage.Tree.SelectedTreeItem = sent;
        // The list of "Gesendet" (not the one before): its mails go to others.
        await WaitAsync(() => vm.MailPage.CurrentFolder == sent && vm.MailPage.Entries.OfType<MessageItemViewModel>().Any(m => m.Sender.StartsWith("An:", StringComparison.Ordinal)));
        var message = vm.MailPage.Entries.OfType<MessageItemViewModel>().First();
        vm.MailPage.SelectedEntry = message;
        await WaitAsync(() => vm.MailPage.OpenAsDraftCommand.CanExecute(null));
        await Snapshots.SaveAsync(window, output, "live-sent-open-as-draft.png");
        await vm.MailPage.OpenAsDraftCommand.ExecuteAsync(null);
        await WaitAsync(() => vm.MailPage.Compose is not null);
        var compose = vm.MailPage.Compose;
        Console.WriteLine($"Opened as draft: to={compose?.To}, subject={compose?.Subject} (sent: {message.Subject}), button shown={vm.MailPage.IsSentFolder}, open={compose is not null}, status={vm.StatusText}");
        await Snapshots.SaveAsync(window, output, "live-open-as-draft.png");
        if (compose is not null)
        {
            compose.AskDiscardAsync = (_, _, _) => Task.FromResult(true); // "Entwurf verwerfen?" – yes
            await compose.DiscardCommand.ExecuteAsync(null);
        }
    }

    // "Kopieren nach …": into a folder of the same account and into the other account (Lea); the originals stay. Then
    // the folder dialog with both accounts, opened again as it was left.
    private static async Task CheckCopyAsync(MainWindowViewModel vm, MainWindow window, string output, string mailHost, string user)
    {
        var inbox = vm.MailPage.Accounts.SelectMany(a => a.AllFolders())
            .First(f => f.Folder.Role == Neruna.Core.Mail.FolderRole.Inbox && f.Account.Account.EmailAddress == user);
        var projects = inbox.Account.AllFolders().First(f => f.Folder.RemoteId == "Projekte");
        var leaInbox = vm.MailPage.Accounts.SelectMany(a => a.AllFolders())
            .First(f => f.Folder.Role == Neruna.Core.Mail.FolderRole.Inbox && f.Account.Account.EmailAddress == "lea@example.com");
        vm.MailPage.Tree.SelectedTreeItem = inbox;
        await WaitAsync(() => vm.MailPage.CurrentFolder == inbox && vm.MailPage.Entries.OfType<MessageItemViewModel>().Any());

        async Task<int> CountAsync(string login, string name)
        {
            using var imap = new MailKit.Net.Imap.ImapClient();
            await imap.ConnectAsync(mailHost, 3143, SecureSocketOptions.None);
            await imap.AuthenticateAsync(login, "geheim");
            var folder = await imap.GetFolderAsync(name);
            await folder.OpenAsync(MailKit.FolderAccess.ReadOnly);
            var count = folder.Count;
            await imap.DisconnectAsync(true);
            return count;
        }

        var message = vm.MailPage.Entries.OfType<MessageItemViewModel>().First();
        var (inboxBefore, projectsBefore, leaBefore) = (await CountAsync(user, "INBOX"), await CountAsync(user, "Projekte"), await CountAsync("lea@example.com", "INBOX"));
        await vm.MailPage.CopyToFolderAsync([message], projects);
        await vm.MailPage.CopyToFolderAsync([message], leaInbox);
        Console.WriteLine($"Copy '{message.Subject}': INBOX {inboxBefore}→{await CountAsync(user, "INBOX")}, Projekte {projectsBefore}→{await CountAsync(user, "Projekte")}, "
            + $"Lea's INBOX {leaBefore}→{await CountAsync("lea@example.com", "INBOX")}; still in the list: {vm.MailPage.Entries.OfType<MessageItemViewModel>().Contains(message)}");

        // Searching all folders finds the original and the copy: each hit says its folder, in the table too.
        vm.MailPage.Search.IsAdvancedSearchOpen = true;
        vm.MailPage.Search.SearchSubject = message.Subject;
        vm.MailPage.Search.SearchScopeChoice = vm.MailPage.Search.SearchScopes.First(s => s.IsAccount && s.Account == inbox.Account);
        await vm.MailPage.Search.RunSearchCommand.ExecuteAsync(null);
        await vm.MailPage.Search.SearchServerCommand.ExecuteAsync(null); // just copied: not in the index on this device yet
        await WaitAsync(() => vm.MailPage.Entries.OfType<MessageItemViewModel>().Count() >= 2);
        vm.MailPage.ListLayout.IsTable = true;
        await Task.Delay(300);
        await Snapshots.SaveAsync(window, output, "live-search-folders-table.png");
        vm.MailPage.ListLayout.IsTable = false;
        Console.WriteLine($"Search over all folders: {string.Join(" | ", vm.MailPage.Entries.OfType<MessageItemViewModel>().Select(m => m.Subject + " in " + m.FolderText))}");
        await vm.MailPage.CloseSearchCommand.ExecuteAsync(null);

        var picker = new FolderPickerViewModel(vm.MailPage.Accounts, inbox, "In welchen Ordner kopieren?");
        picker.Roots[^1].IsExpanded = false;
        var again = new FolderPickerViewModel(vm.MailPage.Accounts, inbox, "In welchen Ordner kopieren?", picker.ExpandedKeys);
        var pickerWindow = new Window { Width = 440, Height = 560, Content = new FolderPickerView { DataContext = again, Margin = new Thickness(20, 16) } };
        pickerWindow.Bind(Window.BackgroundProperty, pickerWindow.GetResourceObservable("PaneBackgroundBrush"));
        pickerWindow.Show();
        await Snapshots.SaveAsync(pickerWindow, output, "live-folder-picker.png");
        Console.WriteLine($"Folder dialog: {again.Roots.Count} accounts, reopened as left: {string.Join(", ", again.Roots.Select(r => r.Name + (r.IsExpanded ? " open" : " closed")))}");
        pickerWindow.Close();
    }

    // Invitations: Marco invites Anna by mail; the bar shows it, "Annehmen" puts it into Anna's calendar (Radicale)
    // and sends Marco the answer. Then the event editor with reminder and attendees, and the reminder window.
    private static async Task CheckInvitationAsync(MainWindowViewModel vm, MainWindow window, string output, string mailHost, string user, IServiceProvider services)
    {
        var tag = Guid.NewGuid().ToString("N")[..6];
        var start = DateTime.Today.AddDays(2).AddHours(14);
        var draft = Neruna.Core.Calendar.EventDraft.New(start) with
        {
            Summary = "Offertbesprechung " + tag,
            Location = "Sitzungszimmer Rigi",
            Attendees = [new Neruna.Core.Calendar.EventAttendee(user, "Anna Muster")],
            Organizer = "marco@example.com",
        };
        var data = Neruna.Core.Calendar.ITip.Request(draft.ToICalendar(null));
        var invite = Neruna.Core.Calendar.ITip.Mail(new MimeKit.MailboxAddress("Marco Bernasconi", "marco@example.com"), [new MimeKit.MailboxAddress("Anna", user)],
            "Einladung: Offertbesprechung " + tag, "Marco lädt Sie ein.", data, "REQUEST");
        using (var smtp = new MailKit.Net.Smtp.SmtpClient())
        {
            await smtp.ConnectAsync(mailHost, 3025, SecureSocketOptions.None);
            await smtp.SendAsync(invite);
            await smtp.DisconnectAsync(true);
        }

        var inbox = vm.MailPage.Accounts.SelectMany(a => a.AllFolders())
            .First(f => f.Folder.Role == Neruna.Core.Mail.FolderRole.Inbox && f.Account.Account.EmailAddress == user);
        vm.MailPage.Tree.SelectedTreeItem = inbox;
        await WaitAsync(() => vm.MailPage.CurrentFolder == inbox && vm.MailPage.Entries.OfType<MessageItemViewModel>().Any(m => m.Subject.EndsWith(tag, StringComparison.Ordinal)));
        vm.MailPage.SelectedEntry = vm.MailPage.Entries.OfType<MessageItemViewModel>().First(m => m.Subject.EndsWith(tag, StringComparison.Ordinal));
        await WaitAsync(() => vm.MailPage.ReadingPane?.Invitation?.CanRespond == true);
        var banner = vm.MailPage.ReadingPane?.Invitation;
        Console.WriteLine($"Invitation bar: {banner?.Heading} | {banner?.When} | {banner?.Status} | conflicts: {banner?.Conflicts ?? "-"}");
        await Snapshots.SaveAsync(window, output, "live-invitation.png");

        Console.WriteLine($"Calendar choice: {banner?.SelectedCalendar?.Name} of [{string.Join(", ", banner?.Calendars.Select(c => c.Name) ?? [])}]");
        await services.GetRequiredService<Neruna.Core.ISettingsStore>().SetDefaultReminderAsync(30);
        await banner!.AcceptCommand.ExecuteAsync(null);
        Console.WriteLine($"Accepted: {banner.Status} {banner.Error} | status bar: {vm.StatusText}");
        Console.WriteLine($"Invitation after answering: in the list={vm.MailPage.Entries.OfType<MessageItemViewModel>().Any(m => m.Subject.EndsWith(tag, StringComparison.Ordinal))}, " +
                          $"now open: {vm.MailPage.SelectedMessage?.Subject}");
        using (var trash = new MailKit.Net.Imap.ImapClient())
        {
            await trash.ConnectAsync(mailHost, 3143, SecureSocketOptions.None);
            await trash.AuthenticateAsync(user, "geheim");
            var folder = await trash.GetFolderAsync("Trash");
            await folder.OpenAsync(MailKit.FolderAccess.ReadOnly);
            Console.WriteLine($"In the trash on the server: {(await folder.SearchAsync(MailKit.Search.SearchQuery.SubjectContains(tag))).Count}");
            await trash.DisconnectAsync(true);
        }
        var calendar = services.GetRequiredService<Neruna.Core.Calendar.CalendarController>();
        var stored = await calendar.FindByUidAsync(Neruna.Core.Calendar.EventDraft.UidOf(data)!);
        Console.WriteLine($"In Anna's calendar: {stored?.Calendar.Name} – {(stored?.Item.ICalendarData.Contains("PARTSTAT=ACCEPTED", StringComparison.Ordinal) == true ? "zugesagt" : "?")}, " +
                          $"reminder {Neruna.Core.Calendar.EventDraft.FromICalendar(stored!.Value.Item.ICalendarData).ReminderMinutes} min");

        using var imap = new MailKit.Net.Imap.ImapClient();
        await imap.ConnectAsync(mailHost, 3143, SecureSocketOptions.None);
        await imap.AuthenticateAsync("marco@example.com", "geheim");
        await imap.Inbox.OpenAsync(MailKit.FolderAccess.ReadOnly);
        var replies = await imap.Inbox.SearchAsync(MailKit.Search.SearchQuery.SubjectContains("Zugesagt: Offertbesprechung " + tag));
        Console.WriteLine($"Answer in Marco's inbox: {replies.Count}");
        await imap.DisconnectAsync(true);

        // The event editor of the accepted meeting (attendee view) and of a new event (reminder, attendees).
        vm.NavigateCommand.Execute(Section.Calendar);
        await vm.CalendarPage.ReloadAsync();
        var occurrence = (await calendar.GetOccurrencesAsync([stored!.Value.Calendar], new DateTimeOffset(start.Date), new DateTimeOffset(start.Date.AddDays(1))))
            .First(o => o.Summary.EndsWith(tag, StringComparison.Ordinal));
        await vm.CalendarPage.OpenOccurrenceAsync(occurrence);
        await vm.Dialogs.OfType<EventDetailsViewModel>().Single().EditCommand.ExecuteAsync(null);
        await WaitAsync(() => vm.Dialogs.OfType<EventEditorViewModel>().Any());
        var editor = vm.Dialogs.OfType<EventEditorViewModel>().Last();
        Console.WriteLine($"Editor as attendee: organizer={editor.Organizer}, can edit attendees={editor.CanEditAttendees}, statuses={string.Join(", ", editor.AttendeeStatuses.Select(a => a.Text + " " + a.State))}");
        await Snapshots.SaveDialogAsync(editor, output, "live-event-attendee.png");
        vm.CloseDialog(editor);

        // A due reminder: an event in 10 minutes with the default reminder (30 min) is due at once.
        var soon = DateTime.Now.AddMinutes(10);
        var newDraft = Neruna.Core.Calendar.EventDraft.New(new DateTime(soon.Year, soon.Month, soon.Day, soon.Hour, soon.Minute, 0), await services.GetRequiredService<Neruna.Core.ISettingsStore>().GetDefaultReminderAsync())
            with { Summary = "Telefon mit Marco " + tag, Location = "Büro" };
        await calendar.SaveEventAsync(stored.Value.Calendar, newDraft);
        var reminders = services.GetRequiredService<ReminderScheduler>();
        await reminders.CheckAsync();
        Console.WriteLine($"Reminder window open: {reminders.Window is not null}");
        if (reminders.Window is { DataContext: ReminderWindowViewModel model } reminderWindow)
        {
            Console.WriteLine("Reminders: " + string.Join(" | ", model.Items.Select(i => $"{i.Title} ({i.When}, {i.Due})")) + $"; snooze choices: {string.Join(", ", model.SnoozeOptions.Select(o => o.Label).Take(3))} …");
            await Snapshots.SaveAsync(reminderWindow, output, "live-reminders.png");
            model.Selected = model.Items.First(i => i.Title.EndsWith(tag, StringComparison.Ordinal));
            model.SnoozeChoice = model.SnoozeOptions.First(o => o.Label == "Bei Beginn");
            await model.SnoozeCommand.ExecuteAsync(null);
            await reminders.CheckAsync();
            Console.WriteLine($"After snoozing until start: this one gone={model.Items.All(i => !i.Title.EndsWith(tag, StringComparison.Ordinal))}, {model.Items.Count} older left");
            if (model.Items.Count > 0)
            {
                await model.DismissAllCommand.ExecuteAsync(null);
            }
        }

        // Leave the calendar as it was (later screenshots show it).
        foreach (var uid in new[] { Neruna.Core.Calendar.EventDraft.UidOf(data)!, Neruna.Core.Calendar.EventDraft.UidOf(newDraft.ToICalendar(null)) })
        {
            if (await calendar.FindByUidAsync(uid!) is { } leftover)
            {
                await calendar.DeleteEventAsync(leftover.Calendar, leftover.Item.RemoteId);
            }
        }

        foreach (var left in await calendar.GetOccurrencesAsync(await calendar.GetCalendarsAsync(), new DateTimeOffset(DateTime.Today.AddDays(-1)), new DateTimeOffset(DateTime.Today.AddDays(3))))
        {
            if (left.Summary.EndsWith(tag, StringComparison.Ordinal) && !left.Calendar.IsReadOnly)
            {
                await calendar.DeleteEventAsync(left.Calendar, left.ObjectRemoteId);
            }
        }
    }

    // Push: a mail sent from outside appears without any manual sync, a notification shows it, a reply being written
    // stays open, and clicking the notification opens the message.
    private static async Task CheckPushAsync(MainWindowViewModel vm, MainWindow window, string output, string mailHost, string user, NotificationService notifications)
    {
        var inbox = vm.MailPage.Accounts.SelectMany(a => a.AllFolders())
            .First(f => f.Folder.Role == Neruna.Core.Mail.FolderRole.Inbox && f.Account.Account.EmailAddress == user);
        vm.MailPage.Tree.SelectedTreeItem = inbox;
        await WaitAsync(() => vm.MailPage.CurrentFolder == inbox && vm.MailPage.Entries.OfType<MessageItemViewModel>().Any(m => m.Subject == "Vertrag zur Unterschrift"));
        await OpenAsync(vm, "Vertrag zur Unterschrift");
        await vm.MailPage.ReplyCommand.ExecuteAsync(null);
        var reply = vm.MailPage.Compose!;
        reply.Subject += " (in Arbeit)";

        var subject = "Push " + Guid.NewGuid().ToString("N")[..6];
        var message = new MimeKit.MimeMessage { Subject = subject, Body = new MimeKit.TextPart("plain") { Text = "Grüezi Anna, kurze Frage zum Vertrag." } };
        message.From.Add(new MimeKit.MailboxAddress("Marco Bernasconi", "marco@example.com"));
        message.To.Add(new MimeKit.MailboxAddress("Anna", user));
        var started = DateTime.Now;
        using (var smtp = new MailKit.Net.Smtp.SmtpClient())
        {
            await smtp.ConnectAsync(mailHost, 3025, SecureSocketOptions.None);
            await smtp.SendAsync(message);
            await smtp.DisconnectAsync(true);
        }

        for (var i = 0; i < 150 && !vm.MailPage.Entries.OfType<MessageItemViewModel>().Any(m => m.Subject == subject); i++)
        {
            await Task.Delay(100);
        }

        var seconds = (DateTime.Now - started).TotalSeconds;
        await WaitAsync(() => notifications.Visible.Count > 0);
        Console.WriteLine($"Push: in list after {seconds:0.0}s={vm.MailPage.Entries.OfType<MessageItemViewModel>().Any(m => m.Subject == subject)}, " +
                          $"reply still open={vm.MailPage.Compose == reply} ({reply.Subject}), notifications={notifications.Visible.Count}");

        Console.WriteLine("All notifications: " + string.Join(" | ", notifications.Visible.Select(w => ((NotificationViewModel)w.DataContext!).Subject)));
        if (notifications.Visible.LastOrDefault() is { DataContext: NotificationViewModel toast } toastWindow)
        {
            Console.WriteLine($"Notification: {toast.Title} | {toast.Sender} | {toast.Subject} | {toast.Preview}");
            await Snapshots.SaveAsync(toastWindow, output, "live-notification.png");
            await reply.SaveOnLeaveAsync();
            await toast.Open();
            await WaitAsync(() => vm.MailPage.SelectedMessage?.Subject == subject && vm.MailPage.ReadingPane?.Message is not null);
            Console.WriteLine($"Notification clicked: opened={vm.MailPage.SelectedMessage?.Subject == subject}");
            foreach (var open in notifications.Visible.ToList())
            {
                open.Close();
            }
        }
    }

    // Closing Neruna with an open, changed draft: "Abbrechen" keeps it open, "Speichern" stores it on the server before
    // closing, "Nicht speichern" stores nothing.
    private static async Task CheckCloseWithDraftAsync(MainWindowViewModel vm, string mailHost, string user)
    {
        var subject = "Beim Beenden " + Guid.NewGuid().ToString("N")[..6];
        await vm.MailPage.NewMailCommand.ExecuteAsync(null);
        var compose = vm.MailPage.Compose!;
        compose.To = "lea@example.com";
        compose.Subject = subject;
        IReadOnlyList<string>? asked = null;

        var mayClose = await vm.PrepareCloseAsync(titles => { asked = titles; return Task.FromResult(CloseChoice.Cancel); });
        Console.WriteLine($"Close, 'Abbrechen': asked about [{string.Join(", ", asked ?? [])}], may close={mayClose}, draft still open={!compose.IsFinished}");

        mayClose = await vm.PrepareCloseAsync(_ => Task.FromResult(CloseChoice.Save));
        Console.WriteLine($"Close, 'Speichern': may close={mayClose}, on server right away: {(await DraftSubjectsAsync(mailHost, user, subject)).Count}");

        vm.MailPage.Compose = null;
        await vm.MailPage.NewMailCommand.ExecuteAsync(null);
        var other = vm.MailPage.Compose!;
        other.Subject = subject + " verworfen";
        mayClose = await vm.PrepareCloseAsync(_ => Task.FromResult(CloseChoice.Discard));
        await Task.Delay(1000);
        Console.WriteLine($"Close, 'Nicht speichern': may close={mayClose}, on server: {(await DraftSubjectsAsync(mailHost, user, subject + " verworfen")).Count}, " +
                          $"asked again={vm.MailPage.UnsavedDrafts.Count > 0}");
        vm.MailPage.Compose = null;
    }

    // Drafts: save (GreenMail has no "Drafts" folder – it is created), change and leave by opening another message
    // (saved again, still one copy), continue it from "Entwürfe", send – then the draft is gone.
    private static async Task CheckDraftsAsync(MainWindowViewModel vm, MainWindow window, string output, string mailHost, string user)
    {
        var subject = "Entwurf " + Guid.NewGuid().ToString("N")[..6];
        await vm.MailPage.NewMailCommand.ExecuteAsync(null);
        var compose = vm.MailPage.Compose!;
        compose.To = "lea@example.com";
        compose.Subject = subject;
        await compose.SaveDraftCommand.ExecuteAsync(null);
        Console.WriteLine($"Draft: {compose.DraftStatus}, dirty={compose.IsDirty}");

        compose.Subject = subject + " überarbeitet";
        await OpenAsync(vm, "Vertrag zur Unterschrift");
        await WaitAsync(() => vm.StatusText?.StartsWith("Entwurf gespeichert", StringComparison.Ordinal) == true);
        Console.WriteLine($"Left the draft: compose open={vm.MailPage.Compose is not null}, status={vm.StatusText}, " +
                          $"on server: {string.Join(" | ", await DraftSubjectsAsync(mailHost, user, subject))}");

        var drafts = vm.MailPage.Accounts.SelectMany(a => a.AllFolders())
            .First(f => f.Folder.Role == Neruna.Core.Mail.FolderRole.Drafts && f.Account.Account.EmailAddress == user);
        vm.MailPage.Tree.SelectedTreeItem = drafts;
        await WaitAsync(() => vm.MailPage.CurrentFolder == drafts && vm.MailPage.Entries.OfType<MessageItemViewModel>().Any(m => m.Subject.StartsWith(subject, StringComparison.Ordinal)));
        vm.MailPage.SelectedEntry = vm.MailPage.Entries.OfType<MessageItemViewModel>().First(m => m.Subject.StartsWith(subject, StringComparison.Ordinal));
        await WaitAsync(() => vm.MailPage.EditDraftCommand.CanExecute(null));
        await vm.MailPage.EditDraftCommand.ExecuteAsync(null);
        await WaitAsync(() => vm.MailPage.Compose is not null);
        if (vm.MailPage.Compose is null)
        {
            Console.WriteLine($"Reopening the draft failed: status={vm.StatusText}, selected={vm.MailPage.SelectedMessage?.Subject}, canEdit={vm.MailPage.EditDraftCommand.CanExecute(null)}");
        }

        var reopened = vm.MailPage.Compose!;
        Console.WriteLine($"Reopened draft: to={reopened.To}, subject={reopened.Subject}, folder name={drafts.Name}");
        await Snapshots.SaveAsync(window, output, "live-draft.png");

        reopened.Sign = false;
        reopened.Encrypt = false;
        await reopened.SendCommand.ExecuteAsync(null);
        await WaitAsync(() => vm.MailPage.Compose is null);
        await Task.Delay(500);
        Console.WriteLine($"Draft sent: {reopened.Error ?? "ok"}, left on server: {(await DraftSubjectsAsync(mailHost, user, subject)).Count}, " +
                          $"in list: {vm.MailPage.Entries.OfType<MessageItemViewModel>().Count(m => m.Subject.StartsWith(subject, StringComparison.Ordinal))}");
    }

    private static async Task<List<string>> DraftSubjectsAsync(string host, string user, string subject)
    {
        using var imap = new MailKit.Net.Imap.ImapClient();
        await imap.ConnectAsync(host, 3143, SecureSocketOptions.None);
        await imap.AuthenticateAsync(user, "geheim");
        var folder = await imap.GetFolderAsync("Drafts");
        await folder.OpenAsync(MailKit.FolderAccess.ReadOnly);
        var found = new List<string>();
        foreach (var uid in await folder.SearchAsync(MailKit.Search.SearchQuery.SubjectContains(subject)))
        {
            var message = await folder.GetMessageAsync(uid);
            found.Add(message.Subject ?? string.Empty);
        }

        await imap.DisconnectAsync(true);
        return found;
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        for (var i = 0; i < 50 && !condition(); i++)
        {
            await Task.Delay(100);
        }
    }

    private static readonly string[] PickSubjects = ["Offerte Netzwerk-Erneuerung Q4", "Newsletter Oktober"];

    // Lea's certificate shows "läuft bald ab": issued by the lab CA on every run, valid 20 days from today. A file
    // from make-certs.sh would simply expire (it did on 27 October 2026 and stopped the whole live run).
    private static System.Security.Cryptography.X509Certificates.X509Certificate2? _lea;

    private static System.Security.Cryptography.X509Certificates.X509Certificate2 LeaCertificate()
    {
        if (_lea is not null)
        {
            return _lea;
        }

        using var ca = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPemFile(
            Path.Combine(CertDir, "testlab-ca.crt"), Path.Combine(CertDir, "testlab-ca.key"));
        using var key = System.Security.Cryptography.RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=Lea Keller, E=lea@example.com", key, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509KeyUsageExtension(
            System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.DigitalSignature | System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.NonRepudiation
            | System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension(
            [new System.Security.Cryptography.Oid("1.3.6.1.5.5.7.3.4")], false));
        var san = new System.Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder();
        san.AddEmailAddress("lea@example.com");
        request.CertificateExtensions.Add(san.Build());
        using var issued = request.Create(ca, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(20),
            System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
        _lea = System.Security.Cryptography.X509Certificates.RSACertificateExtensions.CopyWithPrivateKey(issued, key);
        return _lea;
    }

    // A mail Anna sent to Lea earlier, with an attachment.
    private static async Task SeedSentAsync(string host)
    {
        using var imap = new MailKit.Net.Imap.ImapClient();
        await imap.ConnectAsync(host, 3143, SecureSocketOptions.None);
        await imap.AuthenticateAsync("anna@example.com", "geheim");
        var sent = await imap.GetFolderAsync("Sent");
        var body = new BodyBuilder { TextBody = "Hallo Lea\n\nAnbei das Protokoll.\n\nGruss Anna" };
        body.Attachments.Add("Protokoll.txt", System.Text.Encoding.UTF8.GetBytes("Traktanden …"));
        var message = new MimeMessage { Subject = "Protokoll Sitzung", Body = body.ToMessageBody(), Date = DateTimeOffset.Now.AddHours(-2) };
        message.From.Add(new MailboxAddress("Anna Muster", "anna@example.com"));
        message.To.Add(new MailboxAddress("Lea Keller", "lea@example.com"));
        await sent.AppendAsync(new MailKit.AppendRequest(message, MailKit.MessageFlags.Seen));
        await imap.DisconnectAsync(true);
    }

    private static async Task EnsureFolderAsync(string host, string name)
    {
        using var imap = new MailKit.Net.Imap.ImapClient();
        await imap.ConnectAsync(host, 3143, SecureSocketOptions.None);
        await imap.AuthenticateAsync("anna@example.com", "geheim");
        var root = imap.GetFolder(imap.PersonalNamespaces[0]);
        if ((await root.GetSubfoldersAsync()).All(f => f.Name != name))
        {
            await root.CreateAsync(name, true);
        }

        await imap.DisconnectAsync(true);
    }

    private static async Task SeedMailAsync(string host)
    {
        using var smtp = new SmtpClient();
        await smtp.ConnectAsync(host, 3025, SecureSocketOptions.None);
        await smtp.AuthenticateAsync("marco@example.com", "geheim");

        var offer = new MimeMessage { Subject = "Offerte Netzwerk-Erneuerung Q4" };
        offer.From.Add(new MailboxAddress("Marco Bernasconi", "marco@example.com"));
        offer.To.Add(new MailboxAddress("Anna Muster", "anna@example.com"));
        offer.Cc.Add(new MailboxAddress("Lea Keller", "lea@example.com"));
        var body = new BodyBuilder
        {
            TextBody = "Hallo Anna\n\nAnbei wie besprochen unsere Offerte. Installation in KW 46 möglich.\n\nFreundliche Grüsse\nMarco",
        };
        body.Attachments.Add("Offerte-Q4.pdf", Encoding.UTF8.GetBytes("%PDF-1.4 demo"), new ContentType("application", "pdf"));
        offer.Body = body.ToMessageBody();
        await smtp.SendAsync(offer);

        var html = new MimeMessage { Subject = "Newsletter Oktober" };
        html.From.Add(new MailboxAddress("Example AG", "marco@example.com"));
        html.To.Add(new MailboxAddress("Anna Muster", "anna@example.com"));
        html.Body = new TextPart("html") { Text = "<h1>Neuigkeiten</h1><p>Unser <b>Herbstanlass</b> findet am 24. Oktober statt.</p><ul><li>Apéro</li><li>Vorträge</li></ul>" };
        await smtp.SendAsync(html);

        await smtp.DisconnectAsync(true);
    }

    /// <summary>HTML with an embedded logo and a tracking pixel, an inline PDF, and S/MIME mails from Marco and Lea.</summary>
    private static async Task SeedRichMailAsync(string host)
    {
        using var smtp = new SmtpClient();
        await smtp.ConnectAsync(host, 3025, SecureSocketOptions.None);
        await smtp.AuthenticateAsync("marco@example.com", "geheim");

        var newsletter = NewMessage("Example AG", "marco@example.com", "Newsletter mit Logo");
        var body = new BodyBuilder();
        var logo = body.LinkedResources.Add("logo.png", RenderLogo(), new ContentType("image", "png"));
        logo.ContentId = MimeUtils.GenerateMessageId();
        body.HtmlBody = $"""
            <table width="100%" cellpadding="0" cellspacing="0" style="font-family:Arial">
              <tr><td style="background:#0F6CBD;padding:16px"><img src="cid:{logo.ContentId}" alt="Example AG" width="220"></td></tr>
              <tr><td style="padding:16px">
                <h2 style="color:#0F6CBD">Herbstanlass am 24. Oktober</h2>
                <p>Liebe Kundinnen und Kunden</p>
                <p>Wir laden Sie herzlich zu unserem <b>Herbstanlass</b> ein. Programm:</p>
                <ul><li>17:00 Apéro</li><li>18:00 Vorträge zu IT-Sicherheit</li><li>19:30 Abendessen</li></ul>
                <p><a href="https://example.com/anmeldung">Jetzt anmelden</a></p>
                <img src="https://tracker.example/open.gif?id=4711" width="1" height="1">
              </td></tr>
              <tr><td style="padding:16px;color:#777;font-size:11px">Example AG · Bahnhofstrasse 1 · 8001 Zürich</td></tr>
            </table>
            """;
        body.TextBody = "Herbstanlass am 24. Oktober";
        newsletter.Body = body.ToMessageBody();
        await smtp.SendAsync(newsletter);

        var contract = NewMessage("Marco Bernasconi", "marco@example.com", "Vertrag zur Unterschrift");
        var pdf = new MimePart("application", "pdf")
        {
            Content = new MimeContent(new MemoryStream("%PDF-1.4 Vertrag"u8.ToArray())),
            ContentDisposition = new ContentDisposition(ContentDisposition.Inline) { FileName = "Vertrag-2027.pdf" },
            ContentTransferEncoding = ContentEncoding.Base64,
        };
        contract.Body = new Multipart("mixed") { new TextPart("plain") { Text = "Hallo Anna\n\nAnbei der Vertrag (als Inline-PDF, wie Apple Mail es sendet).\n\nMarco" }, pdf };
        await smtp.SendAsync(contract);

        // Marco signs with his certificate and encrypts for Anna.
        using (var marcoContext = new TemporarySecureMimeContext())
        {
            await using (var p12 = File.OpenRead(Path.Combine(CertDir, "marco.p12")))
            {
                marcoContext.Import(p12, "geheim");
            }

            marcoContext.Import(new Org.BouncyCastle.X509.X509CertificateParser().ReadCertificate(await File.ReadAllBytesAsync(Path.Combine(CertDir, "anna.crt"))));
            var secret = NewMessage("Marco Bernasconi", "marco@example.com", "Vertraulich: Konditionen 2027");
            // Like Thunderbird: format=flowed, long lines soft-wrapped with a trailing space.
            var flowed = new TextPart("plain") { Text = "Hallo Anna\r\n\r\nDie Konditionen für 2027: 12 % Rabatt auf alle Switches, sofern die \r\nBestellung bis Ende November eingeht.\r\nBitte vertraulich behandeln.\r\n\r\nFreundliche Grüsse\r\nMarco\r\n" };
            flowed.ContentType.Format = "flowed";
            secret.Body = flowed;
            secret.SignAndEncrypt(marcoContext);
            await smtp.SendAsync(secret);
        }

        await smtp.DisconnectAsync(true);

        // Lea sends a clear-signed message (her certificate is already in Anna's store).
        using var lea = new SmtpClient();
        await lea.ConnectAsync(host, 3025, SecureSocketOptions.None);
        await lea.AuthenticateAsync("lea@example.com", "geheim");
        using (var leaContext = new TemporarySecureMimeContext())
        {
            using (var p12 = new MemoryStream(new System.Security.Cryptography.X509Certificates.X509Certificate2Collection
                   { LeaCertificate(), System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificateFromFile(Path.Combine(CertDir, "testlab-ca.crt")) }
                   .Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx, "geheim")!))
            {
                leaContext.Import(p12, "geheim");
            }

            var signed = NewMessage("Lea Keller", "lea@example.com", "Signierte Rückmeldung");
            signed.Body = new TextPart("plain") { Text = "Hallo Anna\n\nDie Tickets für die Rigi sind reserviert.\n\nLea" };
            signed.Sign(leaContext);
            await lea.SendAsync(signed);
        }

        await lea.DisconnectAsync(true);
    }

    private static MimeMessage NewMessage(string fromName, string fromAddress, string subject)
    {
        var message = new MimeMessage { Subject = subject };
        message.From.Add(new MailboxAddress(fromName, fromAddress));
        message.To.Add(new MailboxAddress("Anna Muster", "anna@example.com"));
        return message;
    }

    // A small logo rendered with Avalonia itself, so the embedded image is real PNG data.
    private static byte[] RenderLogo()
    {
        var logo = new Border
        {
            Width = 220,
            Height = 48,
            Background = Brushes.White,
            CornerRadius = new CornerRadius(6),
            Child = new TextBlock { Text = "EXAMPLE AG", FontSize = 24, FontWeight = FontWeight.Bold, Foreground = Brush.Parse("#0F6CBD"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        logo.Measure(new Size(220, 48));
        logo.Arrange(new Rect(0, 0, 220, 48));
        using var bitmap = new RenderTargetBitmap(new PixelSize(220, 48));
        bitmap.Render(logo);
        using var stream = new MemoryStream();
        bitmap.Save(stream, PngBitmapEncoderOptions.Default);
        return stream.ToArray();
    }

    private static async Task ChooseCalendarsAsync(MainWindowViewModel vm, Func<CalendarChoiceItem, bool> select)
    {
        vm.CalendarPage.ManageCommand.Execute(null);
        var selection = vm.Dialogs.OfType<CalendarSelectionViewModel>().Single();
        await WaitAsync(() => !selection.IsBusy);
        foreach (var item in selection.Sources.SelectMany(s => s.Calendars))
        {
            item.IsSelected = select(item);
        }

        await selection.ApplyCommand.ExecuteAsync(null);
    }

    private static async Task RemoveServerCalendarAsync(Uri davUrl, string user, string path)
    {
        using var http = new HttpClient();
        http.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":geheim")));
        await http.SendAsync(new HttpRequestMessage(HttpMethod.Delete, new Uri(new Uri(davUrl, "/" + Uri.EscapeDataString(user) + "/"), path)));
    }

    /// <summary>The PDF preview with the mouse: selecting, marking, undoing, and a scanned signature as a stamp (demo mails).</summary>
    public static async Task PdfAsync(string output, string signature)
    {
        var dataDir = Path.Combine(Path.GetTempPath(), "neruna-pdf-" + Guid.NewGuid().ToString("N"));
        await using var services = await AppServices.BuildAsync(new AppOptions(dataDir, Demo: true));
        var vm = services.GetRequiredService<MainWindowViewModel>();
        var window = new MainWindow { DataContext = vm, Width = 1440, Height = 880 };
        window.Show();
        DialogWindow.Attach(vm, services.GetRequiredService<UiLayout>(), window);
        await vm.InitializeAsync();

        // Settings: the picture becomes a stamp.
        vm.NavigateCommand.Execute(Section.Settings);
        vm.SettingsPage.Section = SettingsSection.Pdf;
        await vm.SettingsPage.Pdf.LoadAsync();
        var stamps = vm.SettingsPage.Pdf.Stamps;
        await stamps.OpenImageStampAsync(signature);
        await stamps.ImageStamp!.Updated;
        await Task.Delay(300);
        await Snapshots.SaveAsync(window, output, "pdf-stamp-editor.png");
        await stamps.ImageStamp.SaveCommand.ExecuteAsync(null);
        await Task.Delay(300);
        Console.WriteLine($"Stamps: {string.Join(", ", stamps.Stamps.Select(s => $"{s.Text}{(s.IsImage ? $" (picture {s.Image?.PixelSize}, {s.WidthText})" : "")}"))}; error={stamps.StampError}");
        await Snapshots.SaveAsync(window, output, "pdf-stamps.png");

        // A mail with a PDF.
        vm.NavigateCommand.Execute(Section.Mail);
        foreach (var item in vm.MailPage.Entries.OfType<MessageItemViewModel>().Where(m => m.Summary.HasAttachments).ToList())
        {
            vm.MailPage.SelectedEntry = item;
            await WaitAsync(() => vm.MailPage.ReadingPane is { Attachments.Count: > 0 });
            if (vm.MailPage.ReadingPane!.Attachments.Any(a => a.PreviewKind == Neruna.Core.Mail.AttachmentPreviewKind.Pdf))
            {
                break;
            }
        }

        await vm.MailPage.ReadingPane!.Attachments.First(a => a.PreviewKind == Neruna.Core.Mail.AttachmentPreviewKind.Pdf).ActivateCommand.ExecuteAsync(null);
        var preview = vm.MailPage.ReadingPane.Preview!;
        await WaitAsync(() => preview.CanStamp);
        await Task.Delay(400);
        var page = preview.Pages[0];
        var image = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<Avalonia.Controls.Image>().First(i => i.DataContext is PreviewPage);
        Avalonia.Point At(double x, double y) => image.TranslatePoint(new Avalonia.Point(image.Bounds.Width * x, image.Bounds.Height * y), window)!.Value;
        async Task DragAsync((double X, double Y) from, (double X, double Y) to)
        {
            window.MouseMove(At(from.X, from.Y), Avalonia.Input.RawInputModifiers.None);
            await WaitAsync(() => page.Text is not null);
            window.MouseDown(At(from.X, from.Y), Avalonia.Input.MouseButton.Left);
            window.MouseMove(At((from.X + to.X) / 2, (from.Y + to.Y) / 2), Avalonia.Input.RawInputModifiers.LeftMouseButton);
            window.MouseMove(At(to.X, to.Y), Avalonia.Input.RawInputModifiers.LeftMouseButton);
            window.MouseUp(At(to.X, to.Y), Avalonia.Input.MouseButton.Left);
            await Task.Delay(700);
        }

        window.MouseMove(At(0.5, 0.2), Avalonia.Input.RawInputModifiers.None);
        await WaitAsync(() => page.Text is not null);
        var shown = page.Text!.Characters.Where(c => !string.IsNullOrWhiteSpace(c.Text) && c.Area.Width > 0).ToList();
        Console.WriteLine($"Page text: {shown.Count} characters: {page.Text.TextOf(0, Math.Min(200, page.Text.Characters.Count)).ReplaceLineEndings(" | ")}");
        var (first, last) = (shown[0].Area, shown[Math.Min(45, shown.Count - 1)].Area);
        await DragAsync((first.Left + 0.001, (first.Top + first.Bottom) / 2), (last.Right, (last.Top + last.Bottom) / 2));
        Console.WriteLine($"Selected: «{preview.SelectedText?.ReplaceLineEndings(" | ")}», bar={preview.ShowsSelectionBar}");
        await Snapshots.SaveAsync(window, output, "pdf-selected.png");

        window.KeyPress(Avalonia.Input.Key.C, Avalonia.Input.RawInputModifiers.Control, Avalonia.Input.PhysicalKey.C, "c");
        await Task.Delay(200);
        var copied = window.Clipboard is { } clipboard ? await Avalonia.Input.Platform.ClipboardExtensions.TryGetTextAsync(clipboard) : null;
        Console.WriteLine($"Ctrl+C: {copied == preview.SelectedText}");

        await preview.MarkCommand.ExecuteAsync(AttachmentPreviewViewModel.MarkColors[0]);
        await WaitAsync(() => !preview.IsWriting);
        Console.WriteLine($"Marked: stamped={preview.IsStamped}, undo={preview.CanUndo}, selection={preview.HasSelection}");

        // The marker: a line of text, then a rectangle where there is none.
        preview.ToggleMarkingCommand.Execute(null);
        preview.MarkColor = AttachmentPreviewViewModel.MarkColors[1];
        await DragAsync((last.Left, (last.Top + last.Bottom) / 2), (0.95, (last.Top + last.Bottom) / 2));
        await DragAsync((0.6, 0.36), (0.85, 0.42));
        await WaitAsync(() => !preview.IsWriting);
        await Snapshots.SaveAsync(window, output, "pdf-marked.png");
        window.KeyPress(Avalonia.Input.Key.Z, Avalonia.Input.RawInputModifiers.Control, Avalonia.Input.PhysicalKey.Z, "z");
        await Task.Delay(400);
        window.KeyPress(Avalonia.Input.Key.Escape, Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PhysicalKey.Escape, null);
        await Task.Delay(200);
        Console.WriteLine($"After Ctrl+Z and Escape: marking={preview.IsMarking}, stamped={preview.IsStamped}, undo={preview.CanUndo}");

        // The signature: wider, follows the mouse; one click sets it and the mode ends – a second click does nothing.
        preview.StartStampCommand.Execute(preview.Stamps.First(s => s.IsImage));
        preview.StampWidth = 80;
        await Task.Delay(200);
        window.MouseMove(At(0.3, 0.28), Avalonia.Input.RawInputModifiers.None);
        await Task.Delay(200);
        await Snapshots.SaveAsync(window, output, "pdf-signature-ghost.png");
        window.MouseDown(At(0.3, 0.28), Avalonia.Input.MouseButton.Left);
        window.MouseUp(At(0.3, 0.28), Avalonia.Input.MouseButton.Left);
        await WaitAsync(() => !preview.IsStamping);
        await Task.Delay(300);
        var signed = page.Image;
        window.MouseDown(At(0.7, 0.2), Avalonia.Input.MouseButton.Left);
        window.MouseUp(At(0.7, 0.2), Avalonia.Input.MouseButton.Left);
        await Task.Delay(500);
        Console.WriteLine($"Signed: stamping={preview.IsStamping}, stamped={preview.IsStamped}, second click left it={ReferenceEquals(signed, page.Image)}");
        await Snapshots.SaveAsync(window, output, "pdf-done.png");

        // A quick action's stamp waits for "Weiter" and can be moved.
        await preview.UndoCommand.ExecuteAsync(null);
        var forAction = preview.StampForActionAsync(preview.Stamps[0]);
        await preview.PlaceAsync(page, 0.5, 0.25);
        await preview.PlaceAsync(page, 0.7, 0.3);
        Console.WriteLine($"For an action: waits={!forAction.IsCompleted}, stamping={preview.IsStamping}, confirm={preview.ShowsApply}");
        await Task.Delay(200);
        await Snapshots.SaveAsync(window, output, "pdf-action-stamp.png");
        preview.ApplyStampCommand.Execute(null);
        Console.WriteLine($"Action goes on: {await forAction is not null}");
        await preview.UndoCommand.ExecuteAsync(null);
        await preview.UndoCommand.ExecuteAsync(null);
        await preview.UndoCommand.ExecuteAsync(null);
        Console.WriteLine($"All undone: stamped={preview.IsStamped}, undo={preview.CanUndo}");
        window.Close();
    }

    /// <summary>"Kalender verwalten" with three accounts and many calendars each (Radicale of the test lab).</summary>
    public static async Task CalendarManagementAsync(string output, Uri davUrl)
    {
        var dataDir = Path.Combine(Path.GetTempPath(), "neruna-calendars-" + Guid.NewGuid().ToString("N"));
        await using var services = await AppServices.BuildAsync(new AppOptions(dataDir, Demo: false));
        var setup = services.GetRequiredService<Neruna.Core.Accounts.AccountSetupService>();
        string[] names = ["Kalender", "Team", "Ferien", "Projekt Alpha", "Projekt Beta", "Support-Pikett", "Schulungen", "Raum Zürich", "Raum Bern", "Fahrzeuge", "Geburtstage", "Feiertage"];
        foreach (var (user, count) in new[] { ("anna", 12), ("lea", 5), ("marco", 3) })
        {
            for (var i = 0; i < count; i++)
            {
                await AddServerCalendarAsync(davUrl, user, $"verwalten-{i}/", names[i]);
            }

            var config = new Neruna.Contracts.Discovery.MailProviderConfig("example.com", null, [], [],
                [new Neruna.Contracts.Discovery.DavServerSettings(Neruna.Contracts.Discovery.ServerProtocol.CalDav, davUrl, user)]);
            await setup.CreateAsync(setup.BuildAccount(user, user + "@example.com", config), "geheim");
        }

        var vm = services.GetRequiredService<MainWindowViewModel>();
        var window = new MainWindow { DataContext = vm, Width = 1440, Height = 880 };
        DialogWindow.Attach(vm, vm.Layout, window);
        window.Show();
        await vm.LoadLocalAsync();
        vm.NavigateCommand.Execute(Section.Calendar);
        vm.CalendarPage.ManageCommand.Execute(null);
        var selection = vm.Dialogs.OfType<CalendarSelectionViewModel>().Single();
        await WaitAsync(() => !selection.IsBusy);
        await Task.Delay(300);
        Console.WriteLine("Sources: " + string.Join(", ", selection.Sources.Select(s => $"{s.Title}: {s.Summary}")));
        await Snapshots.SaveAsync(window, output, "calendar-manage.png");
        selection.Filter = "raum";
        await Snapshots.SaveAsync(window, output, "calendar-manage-filter.png");
        selection.Filter = string.Empty;
        selection.SelectedSource = selection.Sources[1];
        await Snapshots.SaveAsync(window, output, "calendar-manage-second.png");
        window.Close();
    }

    private static async Task AddServerCalendarAsync(Uri davUrl, string user, string path, string name)
    {
        using var http = new HttpClient();
        http.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":geheim")));
        var url = new Uri(new Uri(davUrl, "/" + Uri.EscapeDataString(user) + "/"), path);
        await http.SendAsync(new HttpRequestMessage(HttpMethod.Delete, url));
        await MkcolAsync(http, url, "<C:calendar/>", name, "#13A10EFF");
    }

    private static async Task SeedDavAsync(Uri davUrl, string user)
    {
        using var http = new HttpClient();
        http.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":geheim")));
        var home = new Uri(davUrl, "/" + Uri.EscapeDataString(user) + "/");

        await MkcolAsync(http, new Uri(home, "kalender/"), "<C:calendar/>", "Kalender", "#0F6CBDFF");
        await MkcolAsync(http, new Uri(home, "team/"), "<C:calendar/>", "Team", "#C239B3FF");
        await MkcolAsync(http, new Uri(home, "kontakte/"), "<A:addressbook/>", "Kontakte", null);

        var monday = DateTime.Today.AddDays(-(((int)DateTime.Today.DayOfWeek + 6) % 7));
        await PutEventAsync(http, new Uri(home, "kalender/live-standup.ics"), "live-standup", monday.AddHours(9), 15, "Stand-up", "FREQ=WEEKLY;BYDAY=MO,WE,FR");
        await PutEventAsync(http, new Uri(home, "kalender/live-planung.ics"), "live-planung", monday.AddDays(3).AddHours(14), 90, "Quartalsplanung", null);
        await PutEventAsync(http, new Uri(home, "team/live-workshop.ics"), "live-workshop", monday.AddDays(2).AddHours(10), 120, "Kundenworkshop", null);

        await PutAsync(http, new Uri(home, "kontakte/live-marco.vcf"), "BEGIN:VCARD\r\nVERSION:3.0\r\nUID:live-marco\r\nFN:Marco Bernasconi\r\nN:Bernasconi;Marco;;;\r\nORG:Bernasconi Netzwerke AG\r\nTITLE:Verkaufsleiter\r\nEMAIL;TYPE=INTERNET,WORK:marco@example.com\r\nTEL;TYPE=CELL:+41 79 555 12 34\r\nADR;TYPE=WORK:;;Via Cantonale 1;Lugano;;6900;Schweiz\r\nEND:VCARD\r\n", "text/vcard");
        await PutAsync(http, new Uri(home, "kontakte/live-lea.vcf"), "BEGIN:VCARD\r\nVERSION:4.0\r\nUID:urn:uuid:live-lea\r\nFN:Lea Keller\r\nN:Keller;Lea;;;\r\nEMAIL;TYPE=work:lea@example.com\r\nEND:VCARD\r\n", "text/vcard");
    }

    private static Task PutEventAsync(HttpClient http, Uri url, string uid, DateTime start, int minutes, string summary, string? rule) =>
        PutAsync(http, url, $"BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Test//EN\r\nBEGIN:VEVENT\r\nUID:{uid}\r\nDTSTAMP:20260101T000000Z\r\n"
                            + $"DTSTART:{start.ToUniversalTime():yyyyMMdd'T'HHmmss'Z'}\r\nDTEND:{start.AddMinutes(minutes).ToUniversalTime():yyyyMMdd'T'HHmmss'Z'}\r\n"
                            + $"SUMMARY:{summary}\r\n{(rule is null ? string.Empty : "RRULE:" + rule + "\r\n")}END:VEVENT\r\nEND:VCALENDAR\r\n", "text/calendar");

    private static async Task PutAsync(HttpClient http, Uri url, string content, string mediaType)
    {
        var response = await http.PutAsync(url, new StringContent(content, Encoding.UTF8, mediaType));
        response.EnsureSuccessStatusCode();
    }

    private static async Task MkcolAsync(HttpClient http, Uri url, string type, string name, string? color)
    {
        var colorXml = color is null ? string.Empty : $"<I:calendar-color>{color}</I:calendar-color>";
        var body = $"""<?xml version="1.0"?><D:mkcol xmlns:D="DAV:" xmlns:C="urn:ietf:params:xml:ns:caldav" xmlns:A="urn:ietf:params:xml:ns:carddav" xmlns:I="http://apple.com/ns/ical/"><D:set><D:prop><D:resourcetype><D:collection/>{type}</D:resourcetype><D:displayname>{name}</D:displayname>{colorXml}</D:prop></D:set></D:mkcol>""";
        using var request = new HttpRequestMessage(new HttpMethod("MKCOL"), url) { Content = new StringContent(body, Encoding.UTF8, "application/xml") };
        var response = await http.SendAsync(request);
        if (!response.IsSuccessStatusCode && response.StatusCode != System.Net.HttpStatusCode.MethodNotAllowed)
        {
            throw new InvalidOperationException($"MKCOL {url}: {(int)response.StatusCode}");
        }
    }
}
