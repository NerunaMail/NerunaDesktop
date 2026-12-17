using System.Globalization;
using System.Text;
using MimeKit;
using Neruna.Core.Mail;

namespace Neruna.Client.Tests;

public class AttachmentPreviewTests
{
    [Theory]
    [InlineData("application/octet-stream", "Rechnung.PDF", AttachmentPreviewKind.Pdf)]
    [InlineData("application/pdf", "anhang", AttachmentPreviewKind.Pdf)]
    [InlineData("application/octet-stream", "foto.jpeg", AttachmentPreviewKind.Image)]
    [InlineData("image/png", "bild", AttachmentPreviewKind.Image)]
    [InlineData("image/svg+xml", "logo.svg", AttachmentPreviewKind.None)]
    [InlineData("image/heic", "IMG_0001.HEIC", AttachmentPreviewKind.None)]
    [InlineData("application/octet-stream", "setup.exe", AttachmentPreviewKind.None)]
    [InlineData("application/octet-stream", "Weitergeleitet.eml", AttachmentPreviewKind.Message)]
    [InlineData("message/rfc822", "anhang", AttachmentPreviewKind.Message)]
    public void KindByNameOrType(string mimeType, string fileName, AttachmentPreviewKind expected) =>
        Assert.Equal(expected, AttachmentPreview.KindOf(new MimePart(ContentType.Parse(mimeType)), fileName));

    [Fact]
    public void AnAttachedMessageIsShownAsAMessage() =>
        Assert.Equal(AttachmentPreviewKind.Message, AttachmentPreview.KindOf(new MessagePart(), "mail.pdf"));

    [Fact]
    public void RendersPdfPages()
    {
        // Two A4 pages; the first has a black square at the bottom left (PDF origin), the second is empty.
        var rendering = PdfPages.Render(MinimalPdf("0 0 100 100 re f", ""), 0, 10, 200);

        Assert.Equal(2, rendering.PageCount);
        Assert.Equal(2, rendering.Pages.Count);
        var page = rendering.Pages[0];
        Assert.Equal(200, page.Width);
        Assert.Equal(283, page.Height); // 200 × 842 / 595
        Assert.Equal(0, Pixel(page, 5, page.Height - 5));
        Assert.Equal(255, Pixel(page, page.Width - 5, 5));
        Assert.All(rendering.Pages[1].Pixels, b => Assert.Equal(255, b));
    }

    [Fact]
    public void ShowsWhatWasFilledInAForm()
    {
        // Many programs save a filled-in form with the values only and leave drawing them to the viewer
        // (NeedAppearances): without the form environment the page stayed white.
        var rendering = PdfPages.Render(FormPdf("(MMMMMMMMMM)"), 0, 1, 595);

        var page = rendering.Pages[0];
        var field = Enumerable.Range(60, 300).SelectMany(x => Enumerable.Range(842 - 735, 30).Select(y => Pixel(page, x, y)));
        Assert.Contains(field, b => b < 128);
    }

    [Fact]
    public void RendersOnlyTheRequestedPages()
    {
        var rendering = PdfPages.Render(MinimalPdf("", ""), 1, 10, 50);

        Assert.Equal(2, rendering.PageCount);
        Assert.Single(rendering.Pages);
    }

    [Fact]
    public void RejectsWhatIsNoPdf()
    {
        var error = Assert.Throws<PdfPreviewException>(() => PdfPages.Render(Encoding.ASCII.GetBytes("no pdf at all"), 0, 1, 100));
        Assert.Equal(PdfPreviewProblem.Unreadable, error.Problem);
    }

    [Fact]
    public void StampsWhereClickedInItsColour()
    {
        // Top right of the second (empty) page, in red.
        var stamped = PdfPages.Stamp(MinimalPdf("", ""), new PdfStampMark(1, 0.75, 0.2, "Genehmigt", ["Anna Muster", "14.10.2026 15:42"], "#FF0000"));
        var rendering = PdfPages.Render(stamped, 0, 10, 400);

        Assert.Equal(2, rendering.PageCount);
        Assert.All(rendering.Pages[0].Pixels, b => Assert.Equal(255, b)); // the first page stays as it was
        var page = rendering.Pages[1];
        var red = Enumerable.Range(0, page.Height).SelectMany(y => Enumerable.Range(0, page.Width).Select(x => (x, y)))
            .Where(p => IsRed(page, p.x, p.y)).ToList();
        Assert.NotEmpty(red);
        Assert.InRange(red.Average(p => p.x), 0.70 * page.Width, 0.80 * page.Width);
        Assert.InRange(red.Average(p => p.y), 0.17 * page.Height, 0.23 * page.Height);
    }

    [Fact]
    public void WritesOwnTextBelowAndRightOfTheClick()
    {
        var edited = PdfPages.AddText(MinimalPdf(""), new PdfTextMark(0, 0.1, 0.5, "Bezahlt am 14.10.\nVisum AM", "#FF0000", 14));
        var page = PdfPages.Render(edited, 0, 1, 400).Pages[0];
        var red = Enumerable.Range(0, page.Height).SelectMany(y => Enumerable.Range(0, page.Width).Select(x => (x, y)))
            .Where(p => IsRed(page, p.x, p.y)).ToList();
        Assert.NotEmpty(red);
        Assert.InRange(red.Min(p => p.x), 0.09 * page.Width, 0.13 * page.Width);
        Assert.InRange(red.Min(p => p.y), 0.49 * page.Height, 0.52 * page.Height);
        Assert.True(red.Max(p => p.y) > 0.53 * page.Height); // two lines
    }

    [Fact]
    public void StampingKeepsTheOriginal()
    {
        var original = MinimalPdf("0 0 100 100 re f");
        var copy = original.ToArray();
        _ = PdfPages.Stamp(original, new PdfStampMark(0, 0.5, 0.5, "Geprüft", [], "#0F6CBD"));
        Assert.Equal(copy, original);
    }

    // ── Pictures (signatures), text and marks ──

    private const string Line1 = "BT /F1 20 Tf 100 700 Td (Offerte Nummer 4711) Tj ET";
    private const string TwoLines = Line1 + " BT /F1 20 Tf 100 660 Td (Betrag 1250 Franken) Tj ET";

    [Fact]
    public void A_picture_lets_the_page_through_where_it_is_transparent()
    {
        // Left half red, right half transparent; on a page that is black all over.
        var pixels = new byte[20 * 10 * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            if (i / 4 % 20 < 10)
            {
                (pixels[i + 2], pixels[i + 3]) = (255, 255);
            }
        }

        var edited = PdfPages.AddImage(MinimalPdf("0 0 595 842 re f"), new PdfImageMark(0, 0.5, 0.5, pixels, 20, 10, 200));
        var page = PdfPages.Render(edited, 0, 1, 595).Pages[0];
        Assert.True(IsRed(page, 595 / 2 - 50, 421));
        Assert.Equal(0, page.Pixels[(421 * page.Stride) + ((595 / 2 + 50) * 4) + 2]);
        Assert.Equal(0, page.Pixels[((421 + 60) * page.Stride) + ((595 / 2 - 50) * 4) + 2]); // 200 wide, 100 high
        Assert.True(IsRed(page, 595 / 2 - 90, 421 - 40));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public void Text_is_found_and_marked_where_it_is_shown(int rotation)
    {
        var pdf = TextPdf(TwoLines, rotation);
        var text = PdfPages.ReadText(pdf, 0);
        Assert.Contains("Offerte Nummer 4711", text.TextOf(0, text.Characters.Count), StringComparison.Ordinal);

        var start = text.TextOf(0, text.Characters.Count).IndexOf("Nummer", StringComparison.Ordinal);
        var areas = text.AreasOf(start, start + 6); // one for the line; letter by letter where it runs sideways
        Assert.True(rotation != 0 || areas.Count == 1);
        var area = new PdfArea(areas.Min(a => a.Left), areas.Min(a => a.Top), areas.Max(a => a.Right), areas.Max(a => a.Bottom));
        var marked = PdfPages.Highlight(pdf, 0, areas, "#FFEB3B");

        var page = PdfPages.Render(marked, 0, 1, 800).Pages[0];
        var before = PdfPages.Render(pdf, 0, 1, 800).Pages[0];
        var yellow = 0;
        var black = 0;
        for (var y = 0; y < page.Height; y++)
        {
            for (var x = 0; x < page.Width; x++)
            {
                var i = (y * page.Stride) + (x * 4);
                var inside = x >= (area.Left * page.Width) - 2 && x <= (area.Right * page.Width) + 2 && y >= (area.Top * page.Height) - 2 && y <= (area.Bottom * page.Height) + 2;
                if (!inside)
                {
                    Assert.Equal(before.Pixels[i], page.Pixels[i]); // nothing else changed
                }
                else if (page.Pixels[i] < 100 && page.Pixels[i + 2] > 230)
                {
                    yellow++;
                }
                else if (page.Pixels[i + 2] < 60)
                {
                    black++;
                }
            }
        }

        Assert.True(yellow > 200, $"yellow {yellow}");
        Assert.True(black > 20, $"black {black}"); // the writing stays readable
        Assert.Equal(text.TextOf(0, text.Characters.Count), PdfPages.ReadText(marked, 0) is var after ? after.TextOf(0, after.Characters.Count) : null);
    }

    [Fact]
    public void Several_marks_are_kept_next_to_each_other()
    {
        var pdf = PdfPages.Highlight(TextPdf(TwoLines), 0, [new PdfArea(0.1, 0.1, 0.2, 0.15)], "#FF0000");
        pdf = PdfPages.Highlight(pdf, 0, [new PdfArea(0.5, 0.5, 0.6, 0.55)], "#FF0000");
        var page = PdfPages.Render(pdf, 0, 1, 400).Pages[0];
        Assert.True(IsRed(page, 60, (int)(0.125 * page.Height)));
        Assert.True(IsRed(page, 220, (int)(0.525 * page.Height)));
    }

    [Fact]
    public void Selecting_goes_by_characters_words_and_lines()
    {
        var text = PdfPages.ReadText(TextPdf(TwoLines), 0);
        var all = text.TextOf(0, text.Characters.Count);
        var (first, last) = (text.Characters[all.IndexOf("Nummer", StringComparison.Ordinal)].Area, text.Characters[all.IndexOf("1250", StringComparison.Ordinal) + 3].Area);

        // From the first letter of "Nummer" to the end of "1250" on the next line.
        var start = text.PositionAt(first.Left + 0.0005, (first.Top + first.Bottom) / 2);
        var end = text.PositionAt(last.Right + 0.0005, (last.Top + last.Bottom) / 2);
        Assert.Equal("Nummer 4711|Betrag 1250", text.TextOf(start, end).Replace("\r\n", "|", StringComparison.Ordinal));
        Assert.Equal(2, text.AreasOf(start, end).Count);

        var word = text.WordAt(start + 2);
        Assert.Equal("Nummer", text.TextOf(word.Start, word.End));
        var line = text.LineAt(start + 2);
        Assert.Equal("Offerte Nummer 4711", text.TextOf(line.Start, line.End));

        Assert.True(text.IsOver((first.Left + first.Right) / 2, (first.Top + first.Bottom) / 2));
        Assert.False(text.IsOver(0.9, 0.9));
        Assert.Equal(text.Characters.Count, text.PositionAt(0.99, 0.99));
    }

    [Fact]
    public void A_scan_has_no_text()
    {
        var text = PdfPages.ReadText(MinimalPdf("0 0 100 100 re f"), 0);
        Assert.True(text.IsEmpty);
        Assert.Equal(0, text.PositionAt(0.5, 0.5));
        Assert.Empty(text.AreasOf(0, 10));
    }

    private static byte[] TextPdf(string content, int rotation = 0) => Assemble(
    [
        "<< /Type /Catalog /Pages 2 0 R >>",
        "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
        $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Rotate {rotation} /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>",
        $"<< /Length {content.Length} >>\nstream\n{content}\nendstream",
        "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
    ]);

    private static bool IsRed(PdfPageImage page, int x, int y)
    {
        var i = (y * page.Stride) + (x * 4); // BGRA
        return page.Pixels[i + 2] > 200 && page.Pixels[i + 1] < 120 && page.Pixels[i] < 120;
    }

    private static byte Pixel(PdfPageImage page, int x, int y) => page.Pixels[(y * page.Stride) + (x * 4)];

    internal static byte[] MinimalPdf(params string[] pageContents)
    {
        var objects = new List<string> { "<< /Type /Catalog /Pages 2 0 R >>" };
        var kids = string.Join(' ', pageContents.Select((_, i) => $"{3 + (i * 2)} 0 R"));
        objects.Add($"<< /Type /Pages /Kids [{kids}] /Count {pageContents.Length} >>");
        foreach (var (content, i) in pageContents.Select((c, i) => (c, i)))
        {
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Contents {4 + (i * 2)} 0 R >>");
            objects.Add($"<< /Length {content.Length} >>\nstream\n{content}\nendstream");
        }

        return Assemble(objects);
    }

    /// <summary>One empty A4 page with a text field holding <paramref name="value"/> – no appearance stream.</summary>
    private static byte[] FormPdf(string value) => Assemble(
    [
        "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [5 0 R] /NeedAppearances true /DA (/Helv 0 Tf 0 g) /DR << /Font << /Helv 6 0 R >> >> >> >>",
        "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
        "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Contents 4 0 R /Annots [5 0 R] >>",
        "<< /Length 0 >>\nstream\n\nendstream",
        $"<< /Type /Annot /Subtype /Widget /FT /Tx /T (Name) /V {value} /Rect [50 700 450 740] /F 4 /P 3 0 R /DA (/Helv 24 Tf 0 g) >>",
        "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
    ]);

    private static byte[] Assemble(List<string> objects)
    {
        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(pdf.Length);
            pdf.Append(CultureInfo.InvariantCulture, $"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }

        var xref = pdf.Length;
        pdf.Append(CultureInfo.InvariantCulture, $"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            pdf.Append(CultureInfo.InvariantCulture, $"{offset:D10} 00000 n \n");
        }

        pdf.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }
}
