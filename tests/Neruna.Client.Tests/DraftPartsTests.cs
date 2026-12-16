using MimeKit;
using Neruna.Core.Accounts;
using Neruna.Core.Mail;

namespace Neruna.Client.Tests;

public class DraftPartsTests
{
    [Fact]
    public void Text_becomes_one_block_with_line_breaks_as_typed()
    {
        Assert.Equal("<div>Hallo Anna<br><br>bis morgen<br>Gruss</div>", MessageContent.PlainTextToHtmlBlock("Hallo Anna\r\n\nbis morgen\nGruss\n"));
        Assert.Equal("<div><br></div>", MessageContent.PlainTextToHtmlBlock(string.Empty));
        Assert.Equal("Hallo Anna\n\nbis morgen", HtmlText.ToPlainText(MessageContent.PlainTextToHtmlBlock("Hallo Anna\n\nbis morgen")));
    }

    [Fact]
    public void A_saved_reply_comes_back_in_its_parts()
    {
        var original = new MimeMessage { Subject = "Offerte", Body = new TextPart("html") { Text = "<p>Das <b>Original</b></p>" } };
        original.From.Add(new MailboxAddress("Anna", "anna@example.com"));
        var reply = MessageComposer.Reply(original, "ich@example.com", replyAll: false);
        var html = MessageContent.PlainTextToHtmlBlock("Danke\n\nich schaue es an") + "<div><br></div>" + SignatureBlock.Element("<div><div>Gruss</div><b>Ich</b></div>")
            + "<div><br></div>" + reply.HtmlBody;
        var saved = MessageComposer.Build(new MailboxAddress("Ich", "ich@example.com"), reply with { HtmlBody = html }, [], forDraft: true);

        var draft = MessageComposer.FromDraft(saved, "7");
        var parts = DraftParts.Split(draft.HtmlBody!);

        Assert.Equal("Danke\n\nich schaue es an", HtmlText.ToPlainText(parts.OwnHtml));
        Assert.False(parts.IsFormatted);
        Assert.Equal("Gruss\nIch", HtmlText.ToPlainText(parts.SignatureHtml!));
        Assert.Contains("<b>Original</b>", parts.RestHtml, StringComparison.Ordinal);
        Assert.Contains(MessageComposer.QuoteElementId, parts.RestHtml, StringComparison.Ordinal);
        Assert.Equal(saved.MessageId, draft.MessageId);
    }

    [Fact]
    public void Without_signature_the_quote_ends_the_own_text()
    {
        var parts = DraftParts.Split("<html><head><style>p{}</style></head><body><p>Text mit <strong>fett</strong></p><div id=\"neruna-quote\">Von: A</div><p>alt</p></body></html>");

        Assert.Equal("<p>Text mit <strong>fett</strong></p>", parts.OwnHtml);
        Assert.True(parts.IsFormatted);
        Assert.Null(parts.SignatureHtml);
        Assert.Equal("<div id=\"neruna-quote\">Von: A</div><p>alt</p>", parts.RestHtml);
    }

    [Fact]
    public void An_empty_signature_and_nothing_after_it_are_no_parts()
    {
        var parts = DraftParts.Split("<div>Hallo</div><div id=\"neruna-signature\"></div><div><br></div>");

        Assert.Equal(("<div>Hallo</div>", null, null), (parts.OwnHtml, parts.SignatureHtml, parts.RestHtml));
    }

    [Fact]
    public async Task Accounts_synced_in_parallel_are_all_reported()
    {
        await using var env = await TestEnvironment.CreateAsync();
        env.MailServer.Deliver("INBOX", "neu", DateTimeOffset.UtcNow);
        for (var i = 0; i < 4; i++)
        {
            await env.AddAccountAsync(ServiceKind.Mail, i == 2 ? "gibt-es-nicht" : FakeMailProviderFactory.Id);
        }

        var report = await env.Mail.SyncAllAsync(3, TestContext.Current.CancellationToken);

        Assert.Equal((3, 0), (report.SucceededConnections, report.Failures.Count));
        Assert.Single(report.Skipped);
    }
}
