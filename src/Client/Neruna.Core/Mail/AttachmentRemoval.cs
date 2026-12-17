using System.Globalization;
using System.Text;
using MimeKit;
using MimeKit.Cryptography;
using static Neruna.Core.Localization.Texts;

namespace Neruna.Core.Mail;

/// <summary>
/// "Anhang entfernen": a mail without some of its attachments. The mail says at its end what was removed – in one note:
/// removing further ones later adds to it.
/// </summary>
public static class AttachmentRemoval
{
    private const string HtmlMarker = "neruna-removed-attachments";

    // The same in every language, so that the note is found again whatever language it was written in.
    private const string TextMarker = "[Neruna] ";

    /// <summary>Whether the attachment is a part of the mail of its own (not e.g. packed in a winmail.dat).</summary>
    public static bool CanRemove(MimeMessage readable, MimeEntity attachment)
    {
        ArgumentNullException.ThrowIfNull(readable);
        return PathOf(readable.Body, attachment) is not null;
    }

    /// <param name="original">The mail as it is on the server; it is not changed.</param>
    /// <param name="readable">The mail as shown (without its signature layer), which <paramref name="attachments"/> belong to.</param>
    /// <returns>A copy without the attachments. A signature that covered them is gone: it would no longer match.</returns>
    /// <exception cref="InvalidOperationException">An attachment cannot be taken out of this mail (encrypted, packed).</exception>
    public static async Task<MimeMessage> RemoveAsync(MimeMessage original, MimeMessage readable, IReadOnlyCollection<MimeEntity> attachments, DateTime removedAt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(readable);
        ArgumentNullException.ThrowIfNull(attachments);

        using var buffer = new MemoryStream();
        await original.WriteToAsync(buffer, cancellationToken);
        buffer.Position = 0;
        var copy = await MimeMessage.LoadAsync(buffer, cancellationToken);

        // The signature layers the shown mail is without.
        if (readable.Body is not MultipartSigned)
        {
            while (copy.Body is MultipartSigned { Count: > 0 } signed)
            {
                copy.Body = signed[0];
            }
        }

        // Found first, taken out afterwards: the places of the others would shift.
        var places = new List<(MimeEntity Part, List<Multipart> Parents)>();
        var entries = new List<string>();
        foreach (var attachment in attachments)
        {
            if (PathOf(readable.Body, attachment) is not { } path || Find(copy.Body, path) is not { } place
                || place.Part.GetType() != attachment.GetType() || MessageContent.FileNameOf(place.Part) != MessageContent.FileNameOf(attachment))
            {
                throw new InvalidOperationException(T("Aus dieser E-Mail lassen sich Anhänge nicht entfernen."));
            }

            places.Add(place);
            entries.Add(F("{0} ({1}), entfernt am {2}", OneLine(MessageContent.FileNameOf(attachment)), SizeText(SizeOf(attachment)), removedAt.ToString("d", CultureInfo.CurrentCulture)));
        }

        foreach (var (part, parents) in places)
        {
            if (parents.Count == 0)
            {
                copy.Body = null;
                continue;
            }

            parents[^1].Remove(part);

            // A signature further inside (a mailing list wrapped the mail) covers what was removed: its content stays.
            for (var i = parents.Count - 1; i >= 0; i--)
            {
                if (parents[i] is not MultipartSigned { Count: > 0 } inner)
                {
                    continue;
                }

                var content = inner[0];
                if (i == 0)
                {
                    copy.Body = content;
                }
                else if (parents[i - 1].IndexOf(inner) is >= 0 and var index)
                {
                    parents[i - 1][index] = content;
                }
            }
        }

        AddNote(copy, entries);
        return copy;
    }

    private static void AddNote(MimeMessage message, IReadOnlyList<string> entries)
    {
        var (html, text) = message.Body is null ? (null, null) : MessageContent.BodyPartsOf(message.Body);
        if (html is not null)
        {
            SetText(html, WithHtmlNote(html.Text ?? string.Empty, entries));
        }

        if (text is not null)
        {
            SetText(text, WithTextNote(text.Text ?? string.Empty, entries));
        }

        if (html is not null || text is not null)
        {
            return;
        }

        // The mail was nothing but attachments: the note is its text.
        var note = new TextPart("plain");
        SetText(note, WithTextNote(string.Empty, entries));
        switch (message.Body)
        {
            case null or Multipart { Count: 0 }:
                message.Body = note;
                break;
            case Multipart mixed when mixed.ContentType.IsMimeType("multipart", "mixed"):
                mixed.Insert(0, note);
                break;
            case { } rest:
                message.Body = new Multipart("mixed") { note, rest };
                break;
        }
    }

    private static void SetText(TextPart part, string text)
    {
        part.SetText(Encoding.UTF8, text);
        part.ContentTransferEncoding = ContentEncoding.QuotedPrintable;
    }

    internal static string WithTextNote(string text, IReadOnlyList<string> entries)
    {
        var added = string.Concat(entries.Select(e => "- " + e + "\r\n"));
        var body = text.TrimEnd();
        var lines = body.Split('\n');
        var start = Array.FindLastIndex(lines, l => l.StartsWith(TextMarker, StringComparison.Ordinal));

        // Only a note at the very end is this mail's own (a quoted or forwarded one stays as it is).
        if (start >= 0 && start < lines.Length - 1 && lines.Skip(start + 1).All(l => l.StartsWith("- ", StringComparison.Ordinal)))
        {
            return body + "\r\n" + added;
        }

        return (body.Length == 0 ? string.Empty : body + "\r\n\r\n") + TextMarker + T("Entfernte Anhänge:") + "\r\n" + added;
    }

    internal static string WithHtmlNote(string html, IReadOnlyList<string> entries)
    {
        var added = string.Concat(entries.Select(e => "<li>" + System.Net.WebUtility.HtmlEncode(e) + "</li>"));
        var marker = html.LastIndexOf(HtmlMarker, StringComparison.Ordinal);
        if (marker >= 0 && html.IndexOf("</ul>", marker, StringComparison.OrdinalIgnoreCase) is >= 0 and var listEnd && IsEnd(html[(listEnd + 5)..]))
        {
            return html.Insert(listEnd, added);
        }

        var note = $"<div id=\"{HtmlMarker}\" style=\"margin-top:16px;padding-top:8px;border-top:1px solid #c8c8c8;font-family:sans-serif;font-size:12px\">"
            + System.Net.WebUtility.HtmlEncode(T("Entfernte Anhänge:")) + "<ul style=\"margin:4px 0\">" + added + "</ul></div>";
        var end = html.LastIndexOf("</body", StringComparison.OrdinalIgnoreCase);
        if (end < 0)
        {
            end = html.LastIndexOf("</html", StringComparison.OrdinalIgnoreCase);
        }

        return end < 0 ? html + note : html.Insert(end, note);
    }

    // After the list: the note's own </div>, then only the end of the document (within a quote more would follow).
    private static bool IsEnd(string rest)
    {
        rest = rest.Trim();
        foreach (var tag in new[] { "</div>", "</body>", "</html>" })
        {
            if (rest.StartsWith(tag, StringComparison.OrdinalIgnoreCase))
            {
                rest = rest[tag.Length..].TrimStart();
            }
            else if (tag == "</div>")
            {
                return false;
            }
        }

        return rest.Length == 0;
    }

    private static List<int>? PathOf(MimeEntity? root, MimeEntity part)
    {
        if (ReferenceEquals(root, part))
        {
            return [];
        }

        if (root is Multipart multipart)
        {
            for (var i = 0; i < multipart.Count; i++)
            {
                if (PathOf(multipart[i], part) is { } path)
                {
                    path.Insert(0, i);
                    return path;
                }
            }
        }

        return null;
    }

    private static (MimeEntity Part, List<Multipart> Parents)? Find(MimeEntity? root, List<int> path)
    {
        var parents = new List<Multipart>();
        var current = root;
        foreach (var index in path)
        {
            if (current is not Multipart multipart || index >= multipart.Count)
            {
                return null;
            }

            parents.Add(multipart);
            current = multipart[index];
        }

        return current is null ? null : (current, parents);
    }

    private static string OneLine(string name) => string.Join(' ', name.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));

    private static long SizeOf(MimeEntity entity)
    {
        using var measure = new MimeKit.IO.MeasuringStream();
        switch (entity)
        {
            case MimePart { Content: { } content }:
                content.DecodeTo(measure);
                break;
            case MessagePart { Message: { } message }:
                message.WriteTo(measure);
                break;
        }

        return measure.Length;
    }

    private static string SizeText(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024} KB",
        _ => string.Create(CultureInfo.CurrentCulture, $"{bytes / 1024.0 / 1024.0:0.0} MB"),
    };
}
