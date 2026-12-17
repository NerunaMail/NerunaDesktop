using Microsoft.Extensions.DependencyInjection;
using MimeKit;
using Neruna.Contracts.Discovery;
using Neruna.Core;
using Neruna.Core.Accounts;
using Neruna.Core.Mail;
using Neruna.Core.Providers;
using Neruna.Core.Security;
using Neruna.Providers.Imap;

namespace Neruna.Client.Tests;

/// <summary>"Regeln in Neruna": applied to new mail in the inbox by Neruna itself, per account.</summary>
[Collection(Testlab.Name)]
public class LocalRulesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ServerRule Rule(string subject) => new(null, subject, true, [new RuleCondition(RuleField.Subject, subject)]);

    private static async Task<(TestEnvironment Env, ServiceConnection Connection, LocalRuleService Rules)> SetUpAsync(params ServerRule[] rules)
    {
        var env = await TestEnvironment.CreateAsync();
        foreach (var folder in new[] { "Trash", "Rechnungen", "Newsletter" })
        {
            env.MailServer.Folders[folder] = [];
        }

        env.MailServer.SupportsTags = true;
        var connection = await env.AddAccountAsync(ServiceKind.Mail, FakeMailProviderFactory.Id);
        var service = env.Get<LocalRuleService>();
        await env.Mail.SyncAllAsync(Ct);
        await service.SaveRulesAsync(connection.Id, rules, Ct);
        return (env, connection, service);
    }

    private static string[] Subjects(TestEnvironment env, string folder) => [.. env.MailServer.Folders[folder].Select(m => m.Subject)];

    private static MessageSummary New(TestEnvironment env, string subject, string? messageId = null) =>
        env.MailServer.Deliver("INBOX", subject, DateTimeOffset.UtcNow, messageId: messageId);

    [Fact]
    public async Task New_mail_is_moved_deleted_marked_and_tagged()
    {
        var (env, connection, _) = await SetUpAsync(
            Rule("Rechnung") with { MoveTo = "Rechnungen", MarkRead = true, Flag = true, Tag = "$label2" },
            Rule("Werbung") with { Delete = true });
        await using var _env = env;
        New(env, "Ihre RECHNUNG Oktober");
        New(env, "Werbung");
        New(env, "Hallo");

        await env.Mail.SyncAllAsync(Ct);

        Assert.Equal(["Hallo"], Subjects(env, "INBOX"));
        Assert.Equal(["Werbung"], Subjects(env, "Trash"));
        var invoice = Assert.Single(env.MailServer.Folders["Rechnungen"]);
        Assert.Equal(MessageFlags.Seen | MessageFlags.Flagged, invoice.Flags);
        Assert.Equal(["$label2"], invoice.Keywords);
        var inbox = (await env.Mail.FindFolderAsync(connection.Id, FolderRole.Inbox, Ct))!;
        Assert.Equal(["Hallo"], (await env.Mail.GetMessagesAsync(inbox, cancellationToken: Ct)).Select(m => m.Subject));
    }

    [Fact]
    public async Task Mail_there_before_the_rule_stays_until_the_rules_are_applied_by_hand_and_then_nothing_is_forwarded()
    {
        var (env, connection, rules) = await SetUpAsync();
        await using var _env = env;
        New(env, "Rechnung alt");
        await env.Mail.SyncAllAsync(Ct);
        await rules.SaveRulesAsync(connection.Id, [Rule("Rechnung") with { MoveTo = "Rechnungen", ForwardTo = "buch@firma.ch" }], Ct);
        await env.Mail.SyncAllAsync(Ct);
        Assert.Equal(["Rechnung alt"], Subjects(env, "INBOX"));

        Assert.Equal(1, await rules.CountMatchesAsync(connection, Ct));
        Assert.Equal((1, 0), await rules.ApplyNowAsync(connection, Ct));

        Assert.Equal(["Rechnung alt"], Subjects(env, "Rechnungen"));
        Assert.Empty(env.MailServer.Sent);
    }

    [Fact]
    public async Task The_first_sync_of_an_account_and_old_mail_the_server_reports_again_are_left_alone()
    {
        var (env, _, _) = await SetUpAsync(Rule("Rechnung") with { Delete = true });
        await using var _env = env;
        env.MailServer.Deliver("INBOX", "Rechnung von 2024", DateTimeOffset.UtcNow.AddYears(-2));

        await env.Mail.SyncAllAsync(Ct);

        Assert.Equal(["Rechnung von 2024"], Subjects(env, "INBOX"));
    }

    [Fact]
    public async Task What_the_user_puts_back_into_the_inbox_stays_there()
    {
        var (env, connection, _) = await SetUpAsync(Rule("Rechnung") with { MoveTo = "Rechnungen" });
        await using var _env = env;
        New(env, "Rechnung 1");
        await env.Mail.SyncAllAsync(Ct);
        var folders = await env.Mail.GetFoldersAsync(connection.Id, Ct);
        var target = folders.Single(f => f.RemoteId == "Rechnungen");
        var moved = Assert.Single(await env.Mail.GetMessagesAsync(target, cancellationToken: Ct));

        await env.Mail.MoveAsync(connection, target, [moved.RemoteId], folders.Single(f => f.Role == FolderRole.Inbox), Ct);
        await env.Mail.SyncAllAsync(Ct);
        await env.Mail.SyncAllAsync(Ct);

        Assert.Equal(["Rechnung 1"], Subjects(env, "INBOX"));
    }

    [Fact]
    public async Task All_conditions_must_apply_also_in_the_text_and_a_rule_can_end_the_others()
    {
        var (env, _, _) = await SetUpAsync(
            new ServerRule(null, "nie", true, [new(RuleField.From, "bob@example.com"), new(RuleField.Body, "gibt es nicht")], Delete: true),
            new ServerRule(null, "aus", false, [new(RuleField.From, "bob")], Delete: true),
            new ServerRule(null, "Text", true, [new(RuleField.From, "BOB"), new(RuleField.Body, "hallo news")], MoveTo: "Newsletter", Stop: true),
            new ServerRule(null, "danach", true, [new(RuleField.Subject, "News")], MarkRead: true, Flag: true));
        await using var _env = env;
        New(env, "News 1");
        New(env, "Andere News");

        await env.Mail.SyncAllAsync(Ct);

        Assert.Equal(MessageFlags.None, Assert.Single(env.MailServer.Folders["Newsletter"]).Flags);
        Assert.Equal(MessageFlags.Seen | MessageFlags.Flagged, Assert.Single(env.MailServer.Folders["INBOX"]).Flags);
    }

    [Fact]
    public async Task Forwards_once_with_marks_against_loops_and_never_an_automatic_reply()
    {
        var (env, _, _) = await SetUpAsync(Rule("Rechnung") with { ForwardTo = "buch@firma.ch, anna@example.com", MoveTo = "Rechnungen" }, Rule("Rechnung") with { ForwardTo = "BUCH@firma.ch" });
        await using var _env = env;
        New(env, "Rechnung 1");
        var reply = New(env, "Abwesend: Rechnung");
        var message = new MimeMessage { Subject = "Abwesend: Rechnung", Body = new TextPart("plain") { Text = "weg" } };
        message.Headers.Add("Auto-Submitted", "auto-replied");
        env.MailServer.Contents[reply.RemoteId] = message;
        var loop = New(env, "WG: Rechnung");
        var back = new MimeMessage { Subject = "WG: Rechnung", Body = new TextPart("plain") { Text = "x" } };
        back.Headers.Add("X-Loop", "anna@example.com");
        env.MailServer.Contents[loop.RemoteId] = back;

        await env.Mail.SyncAllAsync(Ct);
        await env.Mail.SyncAllAsync(Ct);

        var sent = Assert.Single(env.MailServer.Sent);
        Assert.Equal("WG: Rechnung 1", sent.Subject);
        Assert.Equal("buch@firma.ch", Assert.Single(sent.To.Mailboxes).Address); // not to the account itself
        Assert.Equal("auto-forwarded", sent.Headers["Auto-Submitted"]);
        Assert.Equal("anna@example.com", sent.Headers["X-Loop"]);
        Assert.Equal(3, env.MailServer.Folders["Rechnungen"].Count);
    }

    [Fact]
    public async Task Nothing_is_deleted_for_good_without_a_trash_and_a_missing_folder_leaves_the_mail()
    {
        var (env, _, _) = await SetUpAsync(Rule("Werbung") with { Delete = true }, Rule("Rechnung") with { MoveTo = "Weg" });
        await using var _env = env;
        env.MailServer.Folders.Remove("Trash");
        New(env, "Werbung");
        New(env, "Rechnung");

        await env.Mail.SyncAllAsync(Ct);

        Assert.Equal(["Werbung", "Rechnung"], Subjects(env, "INBOX"));
    }

    [Fact]
    public async Task Moved_mail_is_not_announced()
    {
        var (env, _, _) = await SetUpAsync(Rule("Newsletter") with { MoveTo = "Newsletter" });
        await using var _env = env;
        var push = env.Get<MailPushService>();
        var synced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reported = new TaskCompletionSource<NewMailEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        push.FolderSynced += (_, _) => synced.TrySetResult();
        push.NewMail += (_, e) => reported.TrySetResult(e);
        await push.StartAsync(Ct);
        try
        {
            await synced.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            New(env, "Newsletter 12");
            New(env, "Offerte");
            var e = await reported.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            Assert.Equal("Offerte", Assert.Single(e.Messages).Subject);
        }
        finally
        {
            await push.StopAsync();
        }
    }

    [Fact]
    public async Task Rules_stay_on_this_device_and_go_with_their_account()
    {
        var (env, connection, rules) = await SetUpAsync(Rule("x") with { MarkRead = true });
        await using var _env = env;
        var settings = env.Get<ISettingsStore>();
        Assert.All((await settings.GetAllAsync(Ct)).Keys.Where(k => k.StartsWith("rules.", StringComparison.Ordinal)),
            k => Assert.False(Neruna.Core.Cloud.SettingsBackupService.IsPersonalSetting(k)));

        await rules.PruneAsync(Ct);
        Assert.Single(await rules.GetRulesAsync(connection.Id, Ct));
        await env.Accounts.DeleteAccountAsync((await env.Accounts.GetAccountsAsync(Ct)).Single().Id, Ct);
        await rules.PruneAsync(Ct);
        Assert.DoesNotContain((await settings.GetAllAsync(Ct)).Keys, k => k.StartsWith("rules.", StringComparison.Ordinal));
    }

    /// <summary>NERUNA_TEST_IMAP_HOST=127.0.0.1 dotnet test (GreenMail, see tools/testlab).</summary>
    [Fact]
    public async Task Rules_work_on_a_real_mail_server()
    {
        var host = Environment.GetEnvironmentVariable("NERUNA_TEST_IMAP_HOST");
        Assert.SkipWhen(string.IsNullOrEmpty(host), "NERUNA_TEST_IMAP_HOST not set");
        await using var env = await TestEnvironment.CreateAsync(services => services.AddSingleton<IProviderFactory<IMailProvider>, ImapProviderFactory>());
        const string user = "marco@example.com";
        var run = Guid.NewGuid().ToString("N")[..8]; // the mailbox is shared with other tests
        var imap = new ImapSettings(host!, 3143, SocketSecurity.None, host!, 3025, SocketSecurity.None, user);
        var connection = new ServiceConnection(Guid.NewGuid(), ServiceKind.Mail, ProviderIds.Imap, imap.ToDictionary());
        await env.Get<ICredentialStore>().SetSecretAsync(connection.Id, "geheim", Ct);
        await env.Accounts.SaveAccountAsync(new Account(Guid.NewGuid(), "Regel", user, [connection]), Ct);
        await env.Mail.SyncAllAsync(Ct);
        var folderName = "Regeln-" + run;
        foreach (var name in new[] { "Trash", folderName })
        {
            if ((await env.Mail.GetFoldersAsync(connection.Id, Ct)).All(f => f.Name != name))
            {
                await env.Mail.CreateFolderAsync(connection, name, null, Ct);
            }
        }

        await SendAsync("schon da: Rechnung " + run); // an inbox that was synced before
        await env.Mail.SyncAllAsync(Ct);
        var folders = await env.Mail.GetFoldersAsync(connection.Id, Ct);
        await env.Get<LocalRuleService>().SaveRulesAsync(connection.Id,
            [Rule("Rechnung " + run) with { MoveTo = folders.Single(f => f.Name == folderName).RemoteId, MarkRead = true, Flag = true }, Rule("Werbung " + run) with { Delete = true }], Ct);

        await SendAsync("Rechnung " + run);
        await SendAsync("Werbung " + run);
        await SendAsync("Hallo " + run);
        await env.Mail.SyncAllAsync(Ct);

        Assert.Equal(["Hallo " + run, "schon da: Rechnung " + run], (await InAsync(FolderRole.Inbox, null)).Select(m => m.Subject).Order(StringComparer.Ordinal));
        Assert.Equal(["Werbung " + run], (await InAsync(FolderRole.Trash, null)).Select(m => m.Subject));
        var invoice = Assert.Single(await InAsync(FolderRole.None, folderName));
        Assert.True(invoice.Flags.HasFlag(MessageFlags.Seen | MessageFlags.Flagged));

        async Task SendAsync(string subject)
        {
            var message = new MimeMessage { Subject = subject, Body = new TextPart("plain") { Text = "Text" } };
            message.From.Add(new MailboxAddress("Bob", "bob@example.com"));
            message.To.Add(new MailboxAddress("Regel", user));
            await env.Mail.SendAsync(connection, message, Ct);
        }

        async Task<IReadOnlyList<MessageSummary>> InAsync(FolderRole role, string? name) =>
            [.. (await env.Mail.GetMessagesAsync((await env.Mail.GetFoldersAsync(connection.Id, Ct)).Single(f => name is null ? f.Role == role : f.Name == name), cancellationToken: Ct))
                .Where(m => m.Subject.EndsWith(run, StringComparison.Ordinal))];
    }
}
