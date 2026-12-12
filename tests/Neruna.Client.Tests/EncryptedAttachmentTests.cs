using MimeKit;
using Neruna.Core;
using Neruna.Core.Mail;
using Neruna.Providers.Imap;

namespace Neruna.Client.Tests;

/// <summary>
/// The server sees no attachments inside an encrypted mail: what decrypting found is kept, also through later syncs,
/// so the paperclip shows and "Nur mit Anhang" finds the mail.
/// </summary>
public class EncryptedAttachmentTests
{
    private static MessageSummary Summary(string id, MessageSecurity security, bool hasAttachments = false) =>
        new(id, null, null, "PW-Datei", new MailAddress("Haase", "haase@example.com"), [], new DateTimeOffset(2026, 12, 10, 9, 0, 0, TimeSpan.Zero),
            MessageFlags.None, 1000, hasAttachments, null, security);

    [Fact]
    public async Task Attachments_found_by_decrypting_stay_through_a_sync()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var env = await TestEnvironment.CreateAsync();
        var store = env.Get<IMailStore>();
        var connection = (await env.AddAccountAsync(Neruna.Core.Accounts.ServiceKind.Mail, FakeMailProviderFactory.Id)).Id;
        var folder = Assert.Single(await store.MergeFoldersAsync(connection, [new MailFolder(connection, "INBOX", "Posteingang", null, FolderRole.Inbox, 0, 0, null)], ct));
        await store.ApplySyncResultAsync(folder, new FolderSyncResult("1", false, [Summary("1", MessageSecurity.Encrypted), Summary("2", MessageSecurity.None)],
            new Dictionary<string, MessageFlags>(), [], 2, 0), ct);

        await store.MarkHasAttachmentsAsync(connection, "INBOX", "1", ct);
        // The server reports both again, without attachments.
        await store.ApplySyncResultAsync(folder, new FolderSyncResult("2", false, [Summary("1", MessageSecurity.Encrypted), Summary("2", MessageSecurity.None)],
            new Dictionary<string, MessageFlags>(), [], 2, 0), ct);

        var messages = (await store.GetMessagesAsync(connection, "INBOX", 0, 10, ct)).ToDictionary(m => m.RemoteId);
        Assert.True(messages["1"].HasAttachments);
        Assert.False(messages["2"].HasAttachments);
        Assert.True(new MailSearchQuery(AttachmentsOnly: true).Matches(messages["1"]));
    }

    [Fact]
    public void An_encrypted_pgp_mail_is_encrypted_and_its_attachment_unknown()
    {
        var type = new ContentType("multipart", "encrypted");
        type.Parameters.Add("protocol", "application/pgp-encrypted");

        Assert.Equal(MessageSecurity.Encrypted, ImapMailProvider.SecurityOf(type));
    }
}
