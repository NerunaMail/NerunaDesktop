using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Neruna.Core.Mail;
using static Neruna.Core.Localization.Texts;

namespace Neruna.Desktop.ViewModels;

/// <summary>
/// Text in a PDF: selected with the mouse to copy or mark it, and "Markieren" as a text marker – every drag marks (in a
/// scan, which has no text, the rectangle dragged). Marks are written into the copy of the PDF like stamps; "Rückgängig"
/// takes back marks and stamps.
/// </summary>
internal sealed partial class AttachmentPreviewViewModel
{
    public const string SelectionBlue = "#3390FF";

    // A drag that starts further from any character than this (share of the page) marks a rectangle.
    private const double NearText = 0.03;

    private PreviewPage? _selectedPage;
    private (double X, double Y) _from;
    private (int Start, int End) _anchor;
    private (int Start, int End) _selected;
    private PdfArea? _rectangle;
    private bool _isDragging;
    private Task _writing = Task.CompletedTask;

    public static IReadOnlyList<string> MarkColors { get; } = ["#FFEB3B", "#8CE99A", "#8ECBFF", "#FFA8D0"];

    /// <summary>The marker is in hand: every drag marks.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsSelectionBar))]
    public partial bool IsMarking { get; set; }

    [ObservableProperty]
    public partial string MarkColor { get; set; } = MarkColors[0];

    /// <summary>A mark is being written into the PDF.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEdit))]
    public partial bool IsWriting { get; set; }

    /// <summary>The selected text; null: none.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(ShowsSelectionBar))]
    public partial string? SelectedText { get; set; }

    public bool HasSelection => !string.IsNullOrEmpty(SelectedText);

    /// <summary>"Kopieren" and the colours, once something is selected.</summary>
    public bool ShowsSelectionBar => HasSelection && !IsMarking && !_isDragging;

    /// <summary>"Stempeln", "Text" and "Markieren" can be started.</summary>
    public bool CanEdit => CanStamp && !IsStamping && !IsWriting;

    [RelayCommand]
    private void ToggleMarking()
    {
        if (IsMarking)
        {
            StopMarking();
        }
        else if (CanEdit)
        {
            ClearSelection();
            IsMarking = true;
        }
    }

    [RelayCommand]
    private void StopMarking()
    {
        IsMarking = false;
        ClearSelection();
    }

    /// <summary>Reads the page's text once (when the mouse comes over the page).</summary>
    public async Task ReadTextAsync(PreviewPage page)
    {
        ArgumentNullException.ThrowIfNull(page);
        if (page.Text is not null || _data is not { } data || Attachment.PreviewKind != AttachmentPreviewKind.Pdf)
        {
            return;
        }

        PdfPageText text;
        try
        {
            text = await Task.Run(() => PdfPages.ReadText(data, page.Index));
        }
        catch (PdfPreviewException)
        {
            text = new PdfPageText([]);
        }

        if (!ReferenceEquals(data, _data))
        {
            await ReadTextAsync(page); // changed meanwhile
            return;
        }

        page.Text ??= text;
    }

    /// <summary>The mouse is pressed on a page (position as share of its size).</summary>
    /// <param name="clicks">2: the word, 3: the line.</param>
    /// <returns>Whether a selection or mark begins there.</returns>
    public bool BeginSelection(PreviewPage page, double x, double y, int clicks = 1)
    {
        ArgumentNullException.ThrowIfNull(page);
        ClearSelection();
        if (IsStamping || page.Text is not { } text)
        {
            return false;
        }

        var near = text.Characters.Any(c => c.Area.Width > 0 && x > c.Area.Left - NearText && x < c.Area.Right + NearText && y > c.Area.Top - NearText && y < c.Area.Bottom + NearText);
        if (!near && !IsMarking)
        {
            return false;
        }

        _selectedPage = page;
        _from = (x, y);
        _isDragging = true;
        page.SelectionColor = IsMarking ? MarkColor : SelectionBlue;
        if (near)
        {
            var position = text.PositionAt(x, y);
            _anchor = clicks switch { 1 => (position, position), 2 => text.WordAt(position), _ => text.LineAt(position) };
            _selected = _anchor;
            ShowSelected(page, text);
        }
        else
        {
            _rectangle = new PdfArea(x, y, x, y);
        }

        return true;
    }

    public void ExtendSelection(double x, double y)
    {
        if (!_isDragging || _selectedPage is not { Text: { } text } page)
        {
            return;
        }

        (x, y) = (Math.Clamp(x, 0, 1), Math.Clamp(y, 0, 1));
        if (_rectangle is not null)
        {
            var area = PdfArea.Between(_from.X, _from.Y, x, y);
            _rectangle = area;
            page.Selection = [area];
            return;
        }

        var position = text.PositionAt(x, y);
        _selected = (Math.Min(_anchor.Start, position), Math.Max(_anchor.End, position));
        ShowSelected(page, text);
    }

    /// <summary>The mouse is released: the selection stays – or, with the marker, is marked.</summary>
    public async Task EndSelectionAsync()
    {
        if (!_isDragging)
        {
            return;
        }

        _isDragging = false;
        OnPropertyChanged(nameof(ShowsSelectionBar));
        if (IsMarking)
        {
            await MarkAsync(MarkColor);
        }
        else if (!HasSelection)
        {
            ClearSelection();
        }
    }

    private void ShowSelected(PreviewPage page, PdfPageText text)
    {
        page.Selection = text.AreasOf(_selected.Start, _selected.End);
        SelectedText = text.TextOf(_selected.Start, _selected.End);
    }

    [RelayCommand]
    private void ClearSelection()
    {
        _isDragging = false;
        _selectedPage?.Selection = null;
        _selectedPage = null;
        _rectangle = null;
        _selected = default;
        SelectedText = null;
    }

    /// <summary>Marks what is selected in a colour ("#RRGGBB").</summary>
    [RelayCommand]
    private Task MarkAsync(string? color)
    {
        var page = _selectedPage;
        IReadOnlyList<PdfArea> areas = page?.Selection ?? [];

        // A click without dragging marks nothing.
        areas = [.. areas.Where(a => a.Width > 0.002 && a.Height > 0.002)];
        ClearSelection();
        if (page is null || areas.Count == 0 || !CanStamp || IsStamping || color is null)
        {
            return Task.CompletedTask;
        }

        // Several marks quickly after another: each into the PDF the one before left.
        return _writing = WriteMarkAsync(_writing, page, areas, color);
    }

    private async Task WriteMarkAsync(Task before, PreviewPage page, IReadOnlyList<PdfArea> areas, string color)
    {
        IsWriting = true;
        await before;
        if (_data is not { } data)
        {
            return;
        }

        IsWriting = true;
        try
        {
            var (marked, image) = await Task.Run(() =>
            {
                var result = PdfPages.Highlight(data, page.Index, areas, color);
                return (result, PdfPages.Render(result, page.Index, 1, PdfWidth).Pages[0]);
            });
            Remember(page);
            _data = marked;
            page.Image = ToBitmap(image);
            IsStamped = true;
        }
        catch (PdfPreviewException)
        {
            Problem = T("In diesem PDF kann nichts markiert werden.");
        }
        finally
        {
            IsWriting = false;
        }
    }

    // ── Rückgängig: the PDF before each stamp, text or mark ──

    private const int MaxUndo = 30;
    private const long MaxUndoBytes = 200 * 1024 * 1024;
    private readonly List<(byte[] Data, bool IsStamped, PreviewPage Page, Avalonia.Media.Imaging.Bitmap Image)> _undo = [];

    public bool CanUndo => _undo.Count > 0;

    // Before the change: the PDF, and how the page looks without it.
    private void Remember(PreviewPage page)
    {
        if (_data is { } data)
        {
            _undo.Add((data, IsStamped, page, _placedOn?.Original ?? page.Image));
            while (_undo.Count > MaxUndo || (_undo.Count > 1 && _undo.Sum(u => (long)u.Data.Length) > MaxUndoBytes))
            {
                _undo.RemoveAt(0);
            }

            OnPropertyChanged(nameof(CanUndo));
        }
    }

    [RelayCommand]
    private async Task UndoAsync()
    {
        await _writing;
        if (IsStamping || _undo.Count == 0)
        {
            return;
        }

        var (data, stamped, page, image) = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        ClearSelection();
        _data = data;
        page.Image = image;
        page.Text = null;
        IsStamped = stamped;
        OnPropertyChanged(nameof(CanUndo));
        await ReadTextAsync(page);
    }
}
