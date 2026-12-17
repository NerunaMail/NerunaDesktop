namespace Neruna.Core.Mail;

/// <summary>
/// The signature as editable text in a plain-text form (the phone): it stands below the own text. Found unchanged, the
/// mail gets the formatted signature in its place; changed by hand, it is text like any other.
/// </summary>
public static class SignatureText
{
    /// <summary>Own text, signature and what follows it, an empty line in between.</summary>
    public static string Join(string own, string? signature, string? below = null)
    {
        ArgumentNullException.ThrowIfNull(own);
        var text = string.IsNullOrEmpty(signature) ? own : own.TrimEnd() + "\n\n" + signature;
        return string.IsNullOrEmpty(below) ? text : text.TrimEnd() + "\n\n" + below;
    }

    /// <summary>The text above and below the signature; not found (changed, deleted or none): all of it is the own text.</summary>
    public static (string Own, string Below, bool Found) Split(string text, string? signature)
    {
        ArgumentNullException.ThrowIfNull(text);
        text = text.ReplaceLineEndings("\n");
        if (string.IsNullOrEmpty(signature))
        {
            return (text.TrimEnd(), string.Empty, false);
        }

        // Whole lines only; the last one, should the own text say the same.
        for (var at = text.LastIndexOf(signature, StringComparison.Ordinal); at >= 0;
             at = at == 0 ? -1 : text.LastIndexOf(signature, at + signature.Length - 2, StringComparison.Ordinal))
        {
            var end = at + signature.Length;
            var rest = text.AsSpan(end);
            var line = rest.IndexOf('\n');
            if ((at == 0 || text[at - 1] == '\n') && (line < 0 ? rest : rest[..line]).IsWhiteSpace())
            {
                return (text[..at].TrimEnd(), text[end..].Trim(), true);
            }
        }

        return (text.TrimEnd(), string.Empty, false);
    }

    /// <summary>Another signature in the same place; a changed one stays as text, the new one comes below it.</summary>
    public static string Replace(string text, string? signature, string? by)
    {
        var (own, below, found) = Split(text, signature);
        return found ? Join(own, by, below) : Join(text, by);
    }
}
