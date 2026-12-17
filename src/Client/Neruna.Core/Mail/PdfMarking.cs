using System.Runtime.InteropServices;
using System.Text;

namespace Neruna.Core.Mail;

/// <summary>A part of a page as shown, as shares of its width and height (0 – 1, from the top left).</summary>
public readonly record struct PdfArea(double Left, double Top, double Right, double Bottom)
{
    public double Width => Right - Left;

    public double Height => Bottom - Top;

    public static PdfArea Between(double x1, double y1, double x2, double y2) =>
        new(Math.Min(x1, x2), Math.Min(y1, y2), Math.Max(x1, x2), Math.Max(y1, y2));
}

/// <summary>One character of a page and where it is.</summary>
public readonly record struct PdfChar(string Text, PdfArea Area);

/// <summary>
/// The text of a PDF page with its places, to select it with the mouse. Positions are between the characters
/// (0 = before the first), as in a text field. A scan has no text.
/// </summary>
public sealed class PdfPageText(IReadOnlyList<PdfChar> characters)
{
    public IReadOnlyList<PdfChar> Characters { get; } = characters;

    public bool IsEmpty => Characters.All(c => string.IsNullOrWhiteSpace(c.Text));

    /// <summary>The position in the text nearest to a point of the page.</summary>
    public int PositionAt(double x, double y)
    {
        var best = 0;
        var nearest = double.MaxValue;
        for (var i = 0; i < Characters.Count; i++)
        {
            var area = Characters[i].Area;
            if (!HasPlace(area))
            {
                continue;
            }

            // The line counts first, then the place in it.
            var down = y < area.Top ? area.Top - y : y > area.Bottom ? y - area.Bottom : 0;
            var across = x < area.Left ? area.Left - x : x > area.Right ? x - area.Right : 0;
            var distance = (down * 20) + across;
            if (distance < nearest)
            {
                nearest = distance;
                best = x > (area.Left + area.Right) / 2 ? i + 1 : i;
            }
        }

        return best;
    }

    public bool IsOver(double x, double y) =>
        Characters.Any(c => HasPlace(c.Area) && x >= c.Area.Left && x <= c.Area.Right && y >= c.Area.Top && y <= c.Area.Bottom);

    /// <summary>The word around a position (double click).</summary>
    public (int Start, int End) WordAt(int position) => Around(position, c => c.Length > 0 && (char.IsLetterOrDigit(c, 0) || c is "_" or "-" or "'" or "’"));

    /// <summary>The line around a position (triple click).</summary>
    public (int Start, int End) LineAt(int position) => Around(position, c => c is not ("\r" or "\n"));

    private (int Start, int End) Around(int position, Func<string, bool> belongs)
    {
        var start = Math.Clamp(position, 0, Characters.Count);
        var end = start;
        while (start > 0 && belongs(Characters[start - 1].Text))
        {
            start--;
        }

        while (end < Characters.Count && belongs(Characters[end].Text))
        {
            end++;
        }

        return (start, end);
    }

    public string TextOf(int start, int end)
    {
        var text = new StringBuilder();
        foreach (var character in Characters.Skip(start).Take(end - start))
        {
            text.Append(character.Text);
        }

        return text.ToString();
    }

    /// <summary>The selected part as one area per line.</summary>
    public IReadOnlyList<PdfArea> AreasOf(int start, int end)
    {
        var lines = new List<PdfArea>();
        PdfArea? line = null;
        for (var i = Math.Max(0, start); i < Math.Min(end, Characters.Count); i++)
        {
            var area = Characters[i].Area;
            if (!HasPlace(area))
            {
                continue;
            }

            if (line is { } current && SameLine(current, area))
            {
                line = new PdfArea(Math.Min(current.Left, area.Left), Math.Min(current.Top, area.Top), Math.Max(current.Right, area.Right), Math.Max(current.Bottom, area.Bottom));
                continue;
            }

            if (line is { } finished)
            {
                lines.Add(finished);
            }

            line = area;
        }

        if (line is { } last)
        {
            lines.Add(last);
        }

        return lines;
    }

    private static bool HasPlace(PdfArea area) => area.Width > 0 && area.Height > 0;

    // Mostly at the same height, and not back to the left (the next column) nor far to the right of it.
    private static bool SameLine(PdfArea line, PdfArea next)
    {
        var overlap = Math.Min(line.Bottom, next.Bottom) - Math.Max(line.Top, next.Top);
        return overlap > Math.Min(line.Height, next.Height) / 2 && next.Right >= line.Right - (line.Height * 2) && next.Left - line.Right < line.Height * 4;
    }
}

public static partial class PdfPages
{
    /// <summary>The text of a page with the place of every character, as the page is shown.</summary>
    /// <exception cref="PdfPreviewException">The PDF cannot be read, or is protected by a password.</exception>
    public static PdfPageText ReadText(byte[] pdf, int pageIndex)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        lock (Gate)
        {
            Initialize();
            var buffer = Marshal.AllocHGlobal(pdf.Length);
            var document = IntPtr.Zero;
            var page = IntPtr.Zero;
            var text = IntPtr.Zero;
            try
            {
                Marshal.Copy(pdf, 0, buffer, pdf.Length);
                document = NativeMethods.FPDF_LoadMemDocument(buffer, pdf.Length, IntPtr.Zero);
                if (document == IntPtr.Zero)
                {
                    throw new PdfPreviewException(NativeMethods.FPDF_GetLastError().Value == PasswordError ? PdfPreviewProblem.Password : PdfPreviewProblem.Unreadable);
                }

                page = NativeMethods.FPDF_LoadPage(document, pageIndex);
                text = page == IntPtr.Zero ? IntPtr.Zero : NativeMethods.FPDFText_LoadPage(page);
                if (text == IntPtr.Zero)
                {
                    throw new PdfPreviewException(PdfPreviewProblem.Unreadable);
                }

                var count = Math.Max(0, NativeMethods.FPDFText_CountChars(text));
                var characters = new List<PdfChar>(count);
                for (var i = 0; i < count; i++)
                {
                    var code = NativeMethods.FPDFText_GetUnicode(text, i);
                    var content = code is 0 or > 0x10FFFF ? string.Empty
                        : code is >= 0xD800 and <= 0xDFFF ? ((char)code).ToString()
                        : char.ConvertFromUtf32((int)code);
                    var area = NativeMethods.FPDFText_GetLooseCharBox(text, i, out var box) != 0 ? AsShown(page, box) : default;
                    characters.Add(new PdfChar(content, area));
                }

                return new PdfPageText(characters);
            }
            finally
            {
                if (text != IntPtr.Zero)
                {
                    NativeMethods.FPDFText_ClosePage(text);
                }

                if (page != IntPtr.Zero)
                {
                    NativeMethods.FPDF_ClosePage(page);
                }

                if (document != IntPtr.Zero)
                {
                    NativeMethods.FPDF_CloseDocument(document);
                }

                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    /// <summary>
    /// The PDF with parts of a page marked as with a text marker, as a new file. A highlight annotation: the page itself
    /// stays as it is, and other PDF programs show the marking and can remove it.
    /// </summary>
    /// <param name="color">"#RRGGBB".</param>
    /// <exception cref="PdfPreviewException">The PDF cannot be read or written, or is protected by a password.</exception>
    public static byte[] Highlight(byte[] pdf, int pageIndex, IReadOnlyList<PdfArea> areas, string color)
    {
        ArgumentNullException.ThrowIfNull(areas);
        return areas.Count == 0 ? pdf : Edit(pdf, pageIndex, (_, page) => AddHighlight(page, areas, color), changesContent: false);
    }

    private static void AddHighlight(IntPtr page, IReadOnlyList<PdfArea> areas, string color)
    {
        var annotation = NativeMethods.FPDFPage_CreateAnnot(page, HighlightAnnotation);
        if (annotation == IntPtr.Zero)
        {
            throw new PdfPreviewException(PdfPreviewProblem.Unreadable);
        }

        try
        {
            var (r, g, b) = ParseColor(color);
            _ = NativeMethods.FPDFAnnot_SetColor(annotation, 0, r, g, b, 255);
            _ = NativeMethods.FPDFAnnot_SetFlags(annotation, PrintFlag);
            NativeMethods.Rectangle? all = null;
            foreach (var area in areas)
            {
                var part = OnPage(page, area);
                all = all is { } a
                    ? new() { Left = Math.Min(a.Left, part.Left), Top = Math.Max(a.Top, part.Top), Right = Math.Max(a.Right, part.Right), Bottom = Math.Min(a.Bottom, part.Bottom) }
                    : part;
                var corners = new NativeMethods.Quad
                {
                    X1 = part.Left, Y1 = part.Top, X2 = part.Right, Y2 = part.Top,
                    X3 = part.Left, Y3 = part.Bottom, X4 = part.Right, Y4 = part.Bottom,
                };
                _ = NativeMethods.FPDFAnnot_AppendAttachmentPoints(annotation, ref corners);
            }

            var rectangle = all!.Value;
            if (NativeMethods.FPDFAnnot_SetRect(annotation, ref rectangle) == 0)
            {
                throw new PdfPreviewException(PdfPreviewProblem.Unreadable);
            }
        }
        finally
        {
            NativeMethods.FPDFPage_CloseAnnot(annotation);
        }
    }

    private const int HighlightAnnotation = 9;
    private const int PrintFlag = 4;

    // Fine enough for shares of the page; PDFium maps in whole "pixels" and accounts for rotation and crop box.
    private const int Fine = 100_000;

    private static PdfArea AsShown(IntPtr page, NativeMethods.Rectangle box)
    {
        _ = NativeMethods.FPDF_PageToDevice(page, 0, 0, Fine, Fine, 0, box.Left, box.Top, out var x1, out var y1);
        _ = NativeMethods.FPDF_PageToDevice(page, 0, 0, Fine, Fine, 0, box.Right, box.Bottom, out var x2, out var y2);
        return PdfArea.Between((double)x1 / Fine, (double)y1 / Fine, (double)x2 / Fine, (double)y2 / Fine);
    }

    private static NativeMethods.Rectangle OnPage(IntPtr page, PdfArea area)
    {
        static int Pixel(double share) => (int)Math.Round(Math.Clamp(share, 0, 1) * Fine);
        _ = NativeMethods.FPDF_DeviceToPage(page, 0, 0, Fine, Fine, 0, Pixel(area.Left), Pixel(area.Top), out var x1, out var y1);
        _ = NativeMethods.FPDF_DeviceToPage(page, 0, 0, Fine, Fine, 0, Pixel(area.Right), Pixel(area.Bottom), out var x2, out var y2);
        return new() { Left = (float)Math.Min(x1, x2), Top = (float)Math.Max(y1, y2), Right = (float)Math.Max(x1, x2), Bottom = (float)Math.Min(y1, y2) };
    }

    private static partial class NativeMethods
    {
        // FS_RECTF and FS_QUADPOINTSF
        [StructLayout(LayoutKind.Sequential)]
        internal struct Rectangle
        {
            public float Left;
            public float Top;
            public float Right;
            public float Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct Quad
        {
            public float X1;
            public float Y1;
            public float X2;
            public float Y2;
            public float X3;
            public float Y3;
            public float X4;
            public float Y4;
        }

        [DllImport(Pdfium)]
        internal static extern int FPDF_PageToDevice(IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, double pageX, double pageY, out int deviceX, out int deviceY);

        [DllImport(Pdfium)]
        internal static extern IntPtr FPDFText_LoadPage(IntPtr page);

        [DllImport(Pdfium)]
        internal static extern void FPDFText_ClosePage(IntPtr text);

        [DllImport(Pdfium)]
        internal static extern int FPDFText_CountChars(IntPtr text);

        [DllImport(Pdfium)]
        internal static extern uint FPDFText_GetUnicode(IntPtr text, int index);

        [DllImport(Pdfium)]
        internal static extern int FPDFText_GetLooseCharBox(IntPtr text, int index, out Rectangle box);

        [DllImport(Pdfium)]
        internal static extern IntPtr FPDFPage_CreateAnnot(IntPtr page, int subtype);

        [DllImport(Pdfium)]
        internal static extern void FPDFPage_CloseAnnot(IntPtr annotation);

        [DllImport(Pdfium)]
        internal static extern int FPDFAnnot_SetColor(IntPtr annotation, int type, uint r, uint g, uint b, uint a);

        [DllImport(Pdfium)]
        internal static extern int FPDFAnnot_SetFlags(IntPtr annotation, int flags);

        [DllImport(Pdfium)]
        internal static extern int FPDFAnnot_AppendAttachmentPoints(IntPtr annotation, ref Quad corners);

        [DllImport(Pdfium)]
        internal static extern int FPDFAnnot_SetRect(IntPtr annotation, ref Rectangle rectangle);
    }
}
