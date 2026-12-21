using System.Globalization;
using System.Text;
using MimeKit.Text;

namespace Neruna.Core.Mail;

/// <summary>Turns an HTML body into readable plain text (for previews and until an HTML renderer is integrated).</summary>
public static class HtmlText
{
    // Paragraph-like blocks get an empty line around them …
    private static readonly HashSet<HtmlTagId> ParagraphTags =
    [
        HtmlTagId.P, HtmlTagId.H1, HtmlTagId.H2, HtmlTagId.H3, HtmlTagId.H4, HtmlTagId.H5, HtmlTagId.H6,
        HtmlTagId.BlockQuote, HtmlTagId.Table, HtmlTagId.HR, HtmlTagId.UL, HtmlTagId.OL,
    ];

    // … line-like elements just start a new line (a <div> is a line in common mail editors, including ours).
    private static readonly HashSet<HtmlTagId> LineTags = [HtmlTagId.LI, HtmlTagId.TR];

    public static string ToPlainText(string html)
    {
        ArgumentNullException.ThrowIfNull(html);
        var text = new StringBuilder();
        var skipDepth = 0;

        // Our editor writes a paragraph as a <div> with space below it (inline margin): an empty line in plain text.
        // Only once text follows – an empty line typed there is that empty line, not a second one.
        var spaced = new Stack<bool>();
        var gap = false;

        // Quotes (<blockquote type="cite">) get "> " in front of each line, one ">" per level: from where in the text
        // which level holds, and for each open blockquote whether it is such a quote.
        var levels = new List<(int Start, int Level)> { (0, 0) };
        var quotes = new Stack<bool>();
        var tokenizer = new HtmlTokenizer(new StringReader(html)) { DecodeCharacterReferences = true };

        while (tokenizer.ReadNextToken(out var token))
        {
            switch (token)
            {
                case HtmlTagToken { Id: HtmlTagId.Script or HtmlTagId.Style or HtmlTagId.Head } tag:
                    skipDepth += tag.IsEndTag ? -1 : tag.IsEmptyElement ? 0 : 1;
                    break;
                case HtmlTagToken tag when skipDepth == 0 && ParagraphTags.Contains(tag.Id):
                    AppendLineBreak(text, paragraph: true);
                    if (tag.Id == HtmlTagId.BlockQuote && !tag.IsEndTag)
                    {
                        var isQuote = tag.Attributes.Any(a => string.Equals(a.Name, "type", StringComparison.OrdinalIgnoreCase)
                                                              && string.Equals(a.Value, "cite", StringComparison.OrdinalIgnoreCase));
                        quotes.Push(isQuote);
                        if (isQuote)
                        {
                            levels.Add((text.Length, levels[^1].Level + 1));
                        }
                    }
                    else if (tag.Id == HtmlTagId.BlockQuote && quotes.TryPop(out var wasQuote) && wasQuote)
                    {
                        levels.Add((text.Length, levels[^1].Level - 1));
                    }

                    break;
                case HtmlTagToken { IsEndTag: false } tag when skipDepth == 0 && LineTags.Contains(tag.Id):
                    AppendLineBreak(text, paragraph: false);
                    break;
                case HtmlTagToken { Id: HtmlTagId.Div } div when skipDepth == 0:
                    AppendLineBreak(text, paragraph: false);
                    if (!div.IsEndTag)
                    {
                        spaced.Push(HasSpaceBelow(div));
                    }
                    else if (spaced.TryPop(out var space) && space)
                    {
                        gap = true;
                    }

                    break;
                case HtmlTagToken { Id: HtmlTagId.Br, IsEndTag: false } when skipDepth == 0:
                    // Unlike block boundaries, every <br> counts: "<div><br></div>" is an empty line.
                    gap = false;
                    TrimSpaces(text);
                    if (text.Length > 0)
                    {
                        text.Append('\n');
                    }

                    break;
                case HtmlDataToken data when skipDepth == 0:
                    if (gap && !string.IsNullOrWhiteSpace(data.Data))
                    {
                        AppendLineBreak(text, paragraph: true);
                        gap = false;
                    }

                    AppendCollapsed(text, data.Data);
                    break;
            }
        }

        return levels.Count == 1 ? text.ToString().Trim() : WithQuoteMarks(text.ToString().TrimEnd(), levels);
    }

    // An empty line between two quoted lines belongs to the quote too, as ">" without a space (a space at the end would
    // mean "goes on in the next line" to programs reading format=flowed).
    private static string WithQuoteMarks(string text, List<(int Start, int Level)> levels)
    {
        var lines = text.Split('\n');
        var depth = new int[lines.Length];
        var at = 0;
        var next = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            while (next + 1 < levels.Count && levels[next + 1].Start <= at)
            {
                next++;
            }

            depth[i] = lines[i].Length > 0 ? levels[next].Level : -1;
            at += lines[i].Length + 1;
        }

        var result = new StringBuilder();
        var above = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            var level = depth[i] >= 0 ? depth[i] : Math.Min(above, Array.Find(depth[i..], d => d >= 0));
            above = level;
            result.Append(i > 0 ? "\n" : string.Empty).Append('>', level).Append(level > 0 && lines[i].Length > 0 ? " " : string.Empty).Append(lines[i]);
        }

        return result.ToString().Trim();
    }

    // "margin: 0 0 0.5em 0" or "margin-bottom: 8px" – whatever the unit, more than nothing.
    private static bool HasSpaceBelow(HtmlTagToken tag)
    {
        var below = false;
        foreach (var declaration in (tag.Attributes.FirstOrDefault(a => a.Id == HtmlAttributeId.Style)?.Value ?? string.Empty).Split(';'))
        {
            if (declaration.Split(':', 2) is not [var name, var value])
            {
                continue;
            }

            var sides = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (sides.Length == 0)
            {
                continue;
            }

            switch (name.Trim().ToUpperInvariant())
            {
                case "MARGIN":
                    below = IsPositive(sides[sides.Length > 2 ? 2 : 0]);
                    break;
                case "MARGIN-BOTTOM":
                    below = IsPositive(sides[0]);
                    break;
            }
        }

        return below;
    }

    private static bool IsPositive(string length)
    {
        var digits = length.AsSpan().TrimEnd("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ%");
        return double.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value > 0;
    }

    private static void AppendCollapsed(StringBuilder text, string data)
    {
        foreach (var c in data)
        {
            if (char.IsWhiteSpace(c))
            {
                if (text.Length > 0 && !char.IsWhiteSpace(text[^1]))
                {
                    text.Append(' ');
                }
            }
            else
            {
                text.Append(c);
            }
        }
    }

    private static void TrimSpaces(StringBuilder text)
    {
        while (text.Length > 0 && text[^1] == ' ')
        {
            text.Length--;
        }
    }

    private static void AppendLineBreak(StringBuilder text, bool paragraph)
    {
        TrimSpaces(text);

        if (text.Length == 0)
        {
            return;
        }

        var wanted = paragraph ? 2 : 1;
        var existing = text.Length >= 2 && text[^1] == '\n' && text[^2] == '\n' ? 2 : text[^1] == '\n' ? 1 : 0;
        text.Append('\n', Math.Max(0, wanted - existing));
    }
}
