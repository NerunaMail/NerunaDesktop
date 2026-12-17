using System.Text.RegularExpressions;

namespace Neruna.Core.Mail;

/// <summary>
/// The body of a saved draft in its parts, for a form that edits only the own text as plain text (the phone): what was
/// written, the signature, and what follows it (the quoted message) – the last two stay as they are.
/// </summary>
/// <param name="OwnHtml">The text above the signature or the quote.</param>
/// <param name="SignatureHtml">The content of the signature; null: none.</param>
/// <param name="RestHtml">What comes after the signature, or from the quote on; null: nothing.</param>
public sealed partial record DraftParts(string OwnHtml, string? SignatureHtml, string? RestHtml)
{
    /// <summary>The own text has more than lines and links (bold, lists, pictures, tables): lost when edited as plain text.</summary>
    public bool IsFormatted => HasFormatting(OwnHtml);

    /// <summary>More than lines and links: lost as plain text.</summary>
    public static bool HasFormatting(string html) => FormattingTag().IsMatch(html);

    /// <summary>Plain text written below the signature, above the quote; null: none (then it belongs to <see cref="QuoteHtml"/>).</summary>
    public string? BelowHtml => RestHtml?[..QuoteIndex] is { } below && NullIfEmpty(below) is not null && !HasFormatting(below) ? below : null;

    /// <summary>The quoted message, and anything else after the signature that is not plain text.</summary>
    public string? QuoteHtml => BelowHtml is null ? RestHtml : NullIfEmpty(RestHtml![QuoteIndex..]);

    private int QuoteIndex => QuoteStart().Match(RestHtml!) is { Success: true } quote ? quote.Index : RestHtml!.Length;

    public static DraftParts Split(string html)
    {
        ArgumentNullException.ThrowIfNull(html);
        html = Wrapper().Replace(html, string.Empty);

        var quote = QuoteStart().Match(html);
        if (SignatureStart().Match(html) is { Success: true } signature && (!quote.Success || signature.Index < quote.Index)
            && EndOfDiv(html, signature.Index + signature.Length) is { } end)
        {
            var parts = new DraftParts(html[..signature.Index], NullIfEmpty(html[(signature.Index + signature.Length)..end.Start]), NullIfEmpty(html[end.After..]));

            // The desktop keeps the signature's place even without one: the text on both sides of it is one text then.
            return parts is { SignatureHtml: null, BelowHtml: { } below } ? new DraftParts(parts.OwnHtml + below, null, parts.QuoteHtml) : parts;
        }

        return quote.Success
            ? new DraftParts(html[..quote.Index], null, NullIfEmpty(html[quote.Index..]))
            : new DraftParts(html, null, null);
    }

    // Where the div opened just before is closed again (divs inside it counted).
    private static (int Start, int After)? EndOfDiv(string html, int from)
    {
        var depth = 1;
        foreach (Match tag in DivTag().Matches(html, from))
        {
            depth += tag.Value.StartsWith("</", StringComparison.Ordinal) ? -1 : 1;
            if (depth == 0)
            {
                return (tag.Index, tag.Index + tag.Length);
            }
        }

        return null;
    }

    private static string? NullIfEmpty(string html) => EmptyLines().Replace(html, string.Empty).Trim().Length == 0 ? null : html;

    [GeneratedRegex(@"<head\b.*?</head\s*>|</?(html|body|head)\b[^>]*>|<!doctype[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Wrapper();

    [GeneratedRegex("<div\\b[^>]*\\bid\\s*=\\s*[\"']?neruna-signature\\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex SignatureStart();

    [GeneratedRegex("<div\\b[^>]*\\bid\\s*=\\s*[\"']?neruna-quote\\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex QuoteStart();

    [GeneratedRegex(@"</?div\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex DivTag();

    [GeneratedRegex(@"</?div\b[^>]*>|<br\s*/?>|&nbsp;", RegexOptions.IgnoreCase)]
    private static partial Regex EmptyLines();

    [GeneratedRegex(@"<(b|strong|i|em|u|s|strike|ul|ol|li|table|img|h[1-6]|hr|pre|blockquote|font)\b|\b(font-weight|font-style|text-decoration|background(-color)?)\s*:", RegexOptions.IgnoreCase)]
    private static partial Regex FormattingTag();
}
