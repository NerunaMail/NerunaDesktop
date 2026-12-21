using MimeKit;
using Neruna.Core.Mail;

namespace Neruna.Client.Tests;

/// <summary>Quotes as mail programs write them: blockquote type="cite" in HTML, "&gt; " in plain text.</summary>
public sealed class QuoteTests
{
    [Theory]
    [InlineData("<div>Hallo</div><blockquote type=\"cite\"><div>eins</div><div><br></div><div>zwei</div></blockquote><div>Antwort</div>", "Hallo\n\n> eins\n>\n> zwei\n\nAntwort")]
    [InlineData("<blockquote type=\"CITE\"><p>aussen</p><blockquote type=\"cite\">innen</blockquote></blockquote>", "> aussen\n>\n>> innen")]
    [InlineData("<div>a</div><blockquote style=\"margin: 0 0 0 40px\">eingerückt</blockquote>", "a\n\neingerückt")]
    [InlineData("<blockquote type=\"cite\"><blockquote>x</blockquote>y</blockquote>z", "> x\n>\n> y\n\nz")]
    public void Html_quotes_get_marks_in_plain_text(string html, string expected) => Assert.Equal(expected, HtmlText.ToPlainText(html));

    [Fact]
    public void Quoted_lines_of_a_text_mail_are_shown_as_quotes()
    {
        var html = MessageContent.PlainTextToHtml("Hallo\n> eins\n>\n>> tief\n> > auch\nEnde a > b");

        Assert.Equal(2, html.Split("<blockquote type=\"cite\"").Length - 1);
        Assert.Equal(2, html.Split("</blockquote>").Length - 1);
        Assert.Contains("<div>tief</div><div>auch</div></blockquote></blockquote><div>Ende a &gt; b</div>", html, StringComparison.Ordinal);
        Assert.Equal("Hallo\n\n> eins\n>\n>> tief\n>> auch\n\nEnde a > b", HtmlText.ToPlainText(html));
    }

    [Fact]
    public void Text_written_on_the_phone_keeps_its_quotes()
    {
        var html = MessageContent.PlainTextToHtmlBlock("> Frage\nAntwort");

        Assert.EndsWith("<div>Frage</div></blockquote><div>Antwort</div>", html, StringComparison.Ordinal);
        Assert.Equal("> Frage\n\nAntwort", HtmlText.ToPlainText(html));
    }

    [Fact]
    public void Flowed_text_as_Thunderbird_sends_it_keeps_quote_and_levels()
    {
        const string raw = "From: a@example.org\r\nTo: b@example.org\r\nSubject: x\r\nMIME-Version: 1.0\r\nContent-Type: text/plain; charset=UTF-8; format=flowed\r\n\r\n"
                           + "> Ein langer \r\n> Satz\r\n>> tiefer\r\n\r\nDanke\r\n";
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(raw));
        var html = MessageContent.From(MimeMessage.Load(stream, TestContext.Current.CancellationToken)).Html;

        Assert.Contains("<div>Ein langer Satz</div>", html, StringComparison.Ordinal);
        Assert.Contains("<div>tiefer</div></blockquote></blockquote>", html, StringComparison.Ordinal);
        Assert.Contains("type=\"cite\"", html, StringComparison.Ordinal);
    }
}
