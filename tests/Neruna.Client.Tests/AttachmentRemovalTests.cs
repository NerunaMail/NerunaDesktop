using MimeKit;
using MimeKit.Cryptography;
using Neruna.Core.Accounts;
using Neruna.Core.Mail;

namespace Neruna.Client.Tests;

/// <summary>"Anhang entfernen": the mail without the attachment, with one note that says what was removed.</summary>
public class AttachmentRemovalTests
{
    private static readonly DateTime Day = new(2026, 12, 17, 10, 0, 0);

    private static MimePart File(string name, int size = 3000) => new("application", "pdf")
    {
        Content = new MimeContent(new MemoryStream(new byte[size])),
        ContentDisposition = new ContentDisposition(ContentDisposition.Attachment),
        ContentTransferEncoding = ContentEncoding.Base64,
        FileName = name,
    };

    private static MimeMessage Mail(params MimeEntity[] files)
    {
        var alternative = new MultipartAlternative
        {
            new TextPart("plain") { Text = "Guten Tag\r\n\r\nGrüsse" },
            new TextPart("html") { Text = "<html><body><p>Guten Tag</p><p>Grüsse</p></body></html>" },
        };
        var mixed = new Multipart("mixed") { alternative };
        foreach (var file in files)
        {
            mixed.Add(file);
        }

        var message = new MimeMessage { Subject = "Offerte", MessageId = "offerte@example.com", Body = mixed };
        message.From.Add(new MailboxAddress("Bob", "bob@example.com"));
        message.Headers.Add("X-Custom", "bleibt");
        return message;
    }

    private static Task<MimeMessage> Remove(MimeMessage message, params string[] names) =>
        AttachmentRemoval.RemoveAsync(message, message, [.. Attachments(message).Where(a => names.Contains(MessageContent.FileNameOf(a)))], Day, TestContext.Current.CancellationToken);

    private static IReadOnlyList<MimeEntity> Attachments(MimeMessage message) => MessageContent.From(message).Attachments;

    private static string[] Names(MimeMessage message) => [.. Attachments(message).Select(MessageContent.FileNameOf)];

    private static int Count(string? text, string what) => text!.Split(what).Length - 1;

    [Fact]
    public async Task One_of_several_is_removed_and_named_in_both_versions_of_the_text()
    {
        var mail = Mail(File("a.pdf"), File("b.pdf"));
        var changed = await Remove(mail, "a.pdf");

        Assert.Equal(["b.pdf"], Names(changed));
        Assert.Equal(["a.pdf", "b.pdf"], Names(mail)); // the given one is not touched
        Assert.Equal("offerte@example.com", changed.MessageId);
        Assert.Equal("bleibt", changed.Headers["X-Custom"]);
        Assert.Contains("a.pdf (2 KB)", changed.HtmlBody, StringComparison.Ordinal);
        Assert.Contains("a.pdf (2 KB)", changed.TextBody, StringComparison.Ordinal);
        Assert.Contains("Grüsse", changed.TextBody, StringComparison.Ordinal);
        Assert.EndsWith("</ul></div></body></html>", changed.HtmlBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Removing_further_ones_adds_to_the_same_note()
    {
        var changed = Mail(File("a.pdf"), File("b.pdf"), File("c.pdf"));
        foreach (var name in new[] { "a.pdf", "b.pdf", "c.pdf" })
        {
            changed = await Remove(changed, name);
        }

        Assert.Empty(Names(changed));
        Assert.Equal(1, Count(changed.HtmlBody, "neruna-removed-attachments"));
        Assert.Equal(3, Count(changed.HtmlBody, "<li>"));
        Assert.Equal(1, Count(changed.TextBody, "[Neruna]"));
        Assert.Equal(3, Count(changed.TextBody, "\n- "));
    }

    [Fact]
    public async Task All_at_once_makes_one_note()
    {
        var changed = await Remove(Mail(File("a.pdf"), File("<b>.pdf")), "a.pdf", "<b>.pdf");
        Assert.Empty(Names(changed));
        Assert.Equal(2, Count(changed.HtmlBody, "<li>"));
        Assert.Contains("&lt;b&gt;.pdf", changed.HtmlBody, StringComparison.Ordinal);
    }

    [Fact]
    public void A_note_in_a_quote_belongs_to_the_other_mail()
    {
        var html = AttachmentRemoval.WithHtmlNote("<html><body><p>Text</p></body></html>", ["alt.pdf"]);
        var quoted = AttachmentRemoval.WithHtmlNote("<html><body><p>Antwort</p><blockquote>" + html.Replace("<html><body>", "", StringComparison.Ordinal)
            .Replace("</body></html>", "", StringComparison.Ordinal) + "</blockquote></body></html>", ["neu.pdf"]);
        Assert.Equal(2, Count(quoted, "neruna-removed-attachments"));

        var text = AttachmentRemoval.WithTextNote("Text", ["alt.pdf"]);
        Assert.Equal(2, Count(AttachmentRemoval.WithTextNote(text + "\r\nDanach noch Text", ["neu.pdf"]), "[Neruna]"));
    }

    [Fact]
    public async Task A_mail_that_is_only_an_attachment_becomes_the_note()
    {
        var mail = Mail();
        mail.Body = File("scan.pdf");
        var changed = await Remove(mail, "scan.pdf");
        Assert.Empty(Names(changed));
        Assert.Contains("scan.pdf", changed.TextBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_signature_over_the_removed_attachment_goes()
    {
        var content = Mail(File("a.pdf"), File("b.pdf"));
        MultipartSigned Signed(MimeEntity? entity)
        {
            var signed = new MultipartSigned { entity!, new MimePart("application", "pkcs7-signature") { Content = new MimeContent(new MemoryStream([1, 2, 3])), FileName = "smime.p7s" } };
            signed.ContentType.Parameters["protocol"] = "application/pkcs7-signature";
            return signed;
        }

        // As shown: without the signature layer.
        var original = Mail();
        original.Body = Signed(content.Body);
        var changed = await AttachmentRemoval.RemoveAsync(original, content, [Attachments(content)[0]], Day, TestContext.Current.CancellationToken);
        Assert.Equal(["b.pdf"], Names(changed));
        Assert.DoesNotContain("pkcs7-signature", changed.ToString(), StringComparison.Ordinal);

        // Inside a mail of a mailing list (signed part and its footer).
        var list = Mail();
        list.Body = new Multipart("mixed") { Signed(Mail(File("a.pdf")).Body), new TextPart("plain") { Text = "Liste abbestellen" } };
        changed = await Remove(list, "a.pdf");
        Assert.Empty(Names(changed));
        Assert.DoesNotContain("pkcs7-signature", changed.ToString(), StringComparison.Ordinal);
        Assert.Contains("Liste abbestellen", changed.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_attached_mail_can_be_removed_and_a_foreign_part_is_refused()
    {
        var mail = Mail(new MessagePart("rfc822") { Message = Mail(File("innen.pdf")) });
        Assert.Empty(Names(await Remove(mail, "Offerte.eml")));
        Assert.False(AttachmentRemoval.CanRemove(mail, File("fremd.pdf")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => AttachmentRemoval.RemoveAsync(mail, mail, [File("fremd.pdf")], Day, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task In_the_mailbox_the_new_version_takes_the_place_and_the_original_goes_to_the_trash()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var env = await TestEnvironment.CreateAsync();
        env.MailServer.Folders["Trash"] = [];
        env.MailServer.SupportsTags = true;
        var date = new DateTimeOffset(2026, 11, 9, 9, 0, 0, TimeSpan.Zero);
        var delivered = env.MailServer.Deliver("INBOX", "Offerte", date, MessageFlags.Flagged, "<offerte@example.com>");
        env.MailServer.SetKeywords("INBOX", delivered.RemoteId, ["projekt"]);
        var mail = env.MailServer.Contents[delivered.RemoteId] = Mail(File("a.pdf"), File("b.pdf"));
        var connection = await env.AddAccountAsync(ServiceKind.Mail, FakeMailProviderFactory.Id);
        await env.Mail.SyncAllAsync(ct);
        var inbox = (await env.Mail.GetFoldersAsync(connection.Id, ct)).Single(f => f.Role == FolderRole.Inbox);
        var summary = Assert.Single(await env.Mail.GetMessagesAsync(inbox, cancellationToken: ct));

        // An account that cannot replace messages: refused, nothing changed.
        Assert.False(await env.Mail.CanRemoveAttachmentsAsync(connection));
        await Assert.ThrowsAsync<NotSupportedException>(() => env.Mail.RemoveAttachmentsAsync(connection, inbox, summary, mail, [Attachments(mail)[0]], ct));
        Assert.Equal(delivered.RemoteId, Assert.Single(env.MailServer.Folders["INBOX"]).RemoteId);

        env.MailServer.ExtraCapabilities = MailProviderCapabilities.Replace;
        Assert.True(await env.Mail.CanRemoveAttachmentsAsync(connection));
        var changed = await env.Mail.RemoveAttachmentsAsync(connection, inbox, summary, mail, [Attachments(mail)[0]], ct);

        var there = Assert.Single(env.MailServer.Folders["INBOX"]);
        Assert.Equal(changed.RemoteId, there.RemoteId);
        Assert.NotEqual(delivered.RemoteId, there.RemoteId);
        Assert.Equal(date, there.Date);
        Assert.Equal(MessageFlags.Flagged, there.Flags); // still marked, still unread
        Assert.Equal(["projekt"], there.Keywords);
        Assert.Equal(["b.pdf"], Names(await env.Mail.GetMessageAsync(connection, inbox, changed.RemoteId, ct)));
        Assert.Single(env.MailServer.Folders["Trash"]);
        Assert.Equal(changed.RemoteId, Assert.Single(await env.Mail.GetMessagesAsync(inbox, cancellationToken: ct)).RemoteId);
    }
}
