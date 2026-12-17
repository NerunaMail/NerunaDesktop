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

    // Written on the desktop: the space between its paragraphs was gone when the draft was opened on the phone.
    [Theory]
    [InlineData("<div style=\"margin: 0px 0px 0.5em;\">Hallo</div><div style=\"margin: 0px 0px 0.5em;\">Das ist ein Test.</div><div style=\"margin: 0 0 0.5em 0\">Freundliche Grüsse<br>Josip</div>",
        "Hallo\n\nDas ist ein Test.\n\nFreundliche Grüsse\nJosip")]
    [InlineData("<div style=\"margin-bottom: 8px\">Hallo</div>\n<div style=\"margin-bottom: 8px\"><br></div>\n<div>Test</div>", "Hallo\n\nTest")]
    [InlineData("<div style=\"margin: 0 0 1em 0\">A</div><div style=\"margin: 0 0 1em 0\"><br></div><div style=\"margin: 0 0 1em 0\"><br></div><div>B</div>", "A\n\n\nB")]
    [InlineData("<div style=\"margin: 0px\">A</div><div style=\"margin: 5px 0 0 0\">B</div><div>C</div>", "A\nB\nC")]
    public void Space_between_paragraphs_is_an_empty_line(string html, string expected) =>
        Assert.Equal(expected, HtmlText.ToPlainText("<div style=\"font-family: Arial\">" + html + "</div>"));

    [Theory]
    [InlineData("Hallo\n\nGruss\nIch", "Gruss\nIch", "Hallo", "", true)]
    [InlineData("\n\nGruss\nIch\n", "Gruss\nIch", "", "", true)]
    [InlineData("Hallo\r\n\r\nGruss\r\nIch\r\n\r\nPS: ja", "Gruss\nIch", "Hallo", "PS: ja", true)]
    [InlineData("Hallo\n\nGruss\nIch, abwesend", "Gruss\nIch", "Hallo\n\nGruss\nIch, abwesend", "", false)]
    [InlineData("Ich\nbin da\n\nIch\n\nnicht Ich", "Ich", "Ich\nbin da", "nicht Ich", true)]
    [InlineData("Ich", "Ich", "", "", true)]
    [InlineData("Hallo", null, "Hallo", "", false)]
    public void The_signature_is_found_in_the_text_unless_changed(string text, string? signature, string own, string below, bool found) =>
        Assert.Equal((own, below, found), SignatureText.Split(text, signature));

    [Fact]
    public void Another_signature_takes_its_place()
    {
        var text = SignatureText.Join("Hallo", "Gruss\nA", "PS");

        Assert.Equal("Hallo\n\nGruss\nA\n\nPS", text);
        Assert.Equal("Hallo\n\nLiebe Grüsse\n\nPS", SignatureText.Replace(text, "Gruss\nA", "Liebe Grüsse"));
        Assert.Equal("Hallo\n\nPS", SignatureText.Replace(text, "Gruss\nA", null));
        Assert.Equal("\n\nGruss", SignatureText.Replace(string.Empty, null, "Gruss"));
        Assert.Equal("Hallo\n\nGruss B\n\nNeu", SignatureText.Replace("Hallo\n\nGruss B", "Gruss A", "Neu"));
    }

    [Fact]
    public void Text_below_the_signature_is_not_part_of_the_quote()
    {
        var parts = DraftParts.Split("<div>Hallo</div><div id=\"neruna-signature\">Ich</div><div><br></div><div>PS: ja</div><div id=\"neruna-quote\">Von: A</div><p>alt</p>");

        Assert.Equal("PS: ja", HtmlText.ToPlainText(parts.BelowHtml!));
        Assert.Equal("<div id=\"neruna-quote\">Von: A</div><p>alt</p>", parts.QuoteHtml);
        var without = DraftParts.Split("<div>Hallo</div><div id=\"neruna-signature\">Ich</div><div><br></div><div id=\"neruna-quote\">Von: A</div>");
        var noSignature = DraftParts.Split("<div>Hallo</div><div id=\"neruna-signature\"></div><div>PS: ja</div><div id=\"neruna-quote\">Von: A</div>");
        Assert.Equal(("<div>Hallo</div><div>PS: ja</div>", null, "<div id=\"neruna-quote\">Von: A</div>"), (noSignature.OwnHtml, noSignature.BelowHtml, noSignature.QuoteHtml));
        Assert.Null(without.BelowHtml);
        Assert.Equal("<div><br></div><div id=\"neruna-quote\">Von: A</div>", without.QuoteHtml);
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
