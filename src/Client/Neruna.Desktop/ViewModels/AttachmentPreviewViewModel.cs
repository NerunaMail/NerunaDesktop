using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Neruna.Core.Mail;
using static Neruna.Core.Localization.Texts;

namespace Neruna.Desktop.ViewModels;

/// <summary>What the PDF preview needs from the mail page for stamping: the stamps, the name, answering with the PDF.</summary>
internal interface IAttachmentActions
{
    Task<IReadOnlyList<PdfStamp>> GetStampsAsync();

    /// <summary>The name on the stamp: the one set in the settings, else the person logged in to the computer.</summary>
    Task<string?> GetStampNameAsync();

    /// <summary>Answer or forward the open mail with the (stamped) attachment.</summary>
    Task RespondWithAsync(AttachmentViewModel attachment, byte[] content, QuickActionStepKind kind);

    /// <summary>Writable calendars for the events of an .ics attachment; the default calendar of the mail's account first.</summary>
    Task<IReadOnlyList<Neruna.Core.Calendar.CalendarInfo>> ImportCalendarsAsync();

    /// <summary>The events of an .ics attachment into a calendar (as "Termine importieren").</summary>
    Task<Neruna.Core.Calendar.ImportResult> ImportEventsAsync(Neruna.Core.Calendar.CalendarInfo target, IReadOnlyList<Neruna.Core.Calendar.ImportedEvent> events);
}

/// <summary>One event of an .ics attachment in the preview: what, when, where.</summary>
internal sealed record CalendarPreviewItem(string Title, string When, string? Location, string? Repeats, string? Description)
{
    public bool HasLocation => !string.IsNullOrWhiteSpace(Location);

    public bool HasRepeats => Repeats is not null;

    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
}

/// <summary>One shown page (or the image); the picture changes while a stamp is being placed.</summary>
internal sealed partial class PreviewPage(int index, Bitmap image, double pointWidth = 0) : ObservableObject
{
    public int Index { get; } = index;

    /// <summary>The page's width in PDF points; 0 for an image.</summary>
    public double PointWidth { get; } = pointWidth;

    [ObservableProperty]
    public partial Bitmap Image { get; set; } = image;

    /// <summary>The page's text, once the mouse was over it; null: not read yet.</summary>
    public PdfPageText? Text { get; set; }

    /// <summary>What is selected on the page (or being marked), drawn over it.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<PdfArea>? Selection { get; set; }

    [ObservableProperty]
    public partial string SelectionColor { get; set; } = AttachmentPreviewViewModel.SelectionBlue;
}

/// <summary>
/// An image or PDF attachment shown in the reading pane instead of the message, to check it without opening it in
/// another program. PDF pages are rendered in batches – a page as picture takes several megabytes.
/// </summary>
internal sealed partial class AttachmentPreviewViewModel : ObservableObject
{
    private const int PageBatch = 5;
    private const int PdfWidth = 1100;
    private const int MaxImageWidth = 2400;

    private readonly Action _close;
    private readonly IAttachmentActions? _actions;
    private byte[]? _data;
    private int _pageCount;

    /// <param name="content">Already changed content (stamped by an earlier step of a quick action) instead of the attachment's.</param>
    public AttachmentPreviewViewModel(AttachmentViewModel attachment, Action close, IAttachmentActions? actions = null, byte[]? content = null,
        Func<MimeKit.MimeMessage, ReadingPaneViewModel>? showMessage = null)
    {
        Attachment = attachment;
        _showMessage = showMessage;
        _close = close;
        _actions = actions;
        _data = content;
        IsStamped = content is not null;
        Pages.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ShowsZoom));
    }

    public AttachmentViewModel Attachment { get; }

    private readonly Func<MimeKit.MimeMessage, ReadingPaneViewModel>? _showMessage;

    /// <summary>An attached mail (.eml), shown as a message – its attachments open the same way.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsZoom))]
    public partial ReadingPaneViewModel? Message { get; set; }

    public ObservableCollection<PreviewPage> Pages { get; } = [];

    // ── Zoom: 100 % is the page as it opens (fitted to the pane, a small picture at its own size); not remembered. ──

    private static readonly double[] ZoomSteps = [0.25, 0.33, 0.5, 0.67, 0.75, 0.9, 1, 1.1, 1.25, 1.5, 1.75, 2, 2.5, 3, 4];

    /// <summary>Pages or a picture are shown (not an attached mail): the zoom bar below.</summary>
    public bool ShowsZoom => Message is null && Pages.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ZoomText), nameof(ZoomSlider))]
    public partial double Zoom { get; set; } = 1;

    partial void OnZoomChanged(double value)
    {
        var clamped = Math.Clamp(value, ZoomSteps[0], ZoomSteps[^1]);
        if (Math.Abs(clamped - value) > 0.0001)
        {
            Zoom = clamped;
        }
    }

    public string ZoomText => $"{Math.Round(Zoom * 100).ToString(System.Globalization.CultureInfo.CurrentCulture)} %";

    /// <summary>The slider: −2 … 2 for 25 % … 400 %, 100 % in the middle.</summary>
    public double ZoomSlider
    {
        get => Math.Log2(Zoom);
        set => Zoom = Math.Round(Math.Pow(2, value), 2);
    }

    /// <summary>The width the pages have at 100 % (set by the view from the pane's width).</summary>
    [ObservableProperty]
    public partial double ViewWidth { get; set; }

    [RelayCommand]
    private void ZoomIn() => Zoom = ZoomSteps.FirstOrDefault(s => s > Zoom + 0.001, ZoomSteps[^1]);

    [RelayCommand]
    private void ZoomOut() => Zoom = ZoomSteps.LastOrDefault(s => s < Zoom - 0.001, ZoomSteps[0]);

    [RelayCommand]
    private void ResetZoom() => Zoom = 1;

    // ── Stamping: a click on a page writes the stamp into a copy of the PDF and shows that page anew (as it will be
    //    saved). A stamp is kept at once and the mode ends ("Rückgängig" takes it back); own text, and the stamp of a
    //    quick action (which goes on from there), are confirmed first, and another click moves them. ──

    /// <summary>The stamps to choose from ("Stempeln" menu).</summary>
    public ObservableCollection<PdfStamp> Stamps { get; } = [];

    /// <summary>A PDF that could be read, on the mail page: it can be stamped.</summary>
    public bool CanStamp => _actions is not null && Attachment.PreviewKind == AttachmentPreviewKind.Pdf && Problem is null && Pages.Count > 0;

    /// <summary>The stamp being placed (the bar with the hint shows).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStamping), nameof(StampHint), nameof(CanEdit), nameof(IsPlacingImage), nameof(ShowsApply), nameof(CancelLabel))]
    public partial PdfStamp? ActiveStamp { get; set; }

    /// <summary>A stamp with a picture is being placed: the bar has a slider for its width.</summary>
    public bool IsPlacingImage => ActiveStamp is { IsImage: true };

    /// <summary>The width of the picture being placed, in millimetres; starts with the stamp's own.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StampWidthText))]
    public partial double StampWidth { get; set; } = 50;

    public string StampWidthText => F("{0} mm", Math.Round(StampWidth));

    partial void OnStampWidthChanged(double value) => _ = RedrawAsync();

    /// <summary>The picture of the stamp being placed.</summary>
    public StampPicture? StampPicture { get; private set; }

    /// <summary>The same for the screen (at the mouse).</summary>
    public Bitmap? StampBitmap { get; private set; }

    private const double PointsPerMillimetre = 72 / 25.4;

    public double StampPoints => StampWidth * PointsPerMillimetre;

    /// <summary>Own text being placed ("Text"): the bar has a field for it, size and colour.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStamping), nameof(StampHint), nameof(CanEdit), nameof(ShowsApply), nameof(CancelLabel))]
    public partial bool IsAddingText { get; set; }

    /// <summary>A stamp or text is being placed: clicks on a page place it.</summary>
    public bool IsStamping => ActiveStamp is not null || IsAddingText;

    [ObservableProperty]
    public partial string TextContent { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string TextColor { get; set; } = "#000000";

    [ObservableProperty]
    public partial float TextSize { get; set; } = 11;

    public static IReadOnlyList<string> TextColors { get; } = ["#000000", .. QuickActionService.Colors];

    public static IReadOnlyList<float> TextSizes { get; } = [8, 9, 10, 11, 12, 14, 16, 20, 24];

    // Where was clicked: changing the text, its size or colour, or the picture's width shows it there again.
    private (PreviewPage Page, double X, double Y)? _placedAt;

    partial void OnTextContentChanged(string value) => _ = RedrawAsync();

    partial void OnTextColorChanged(string value) => _ = RedrawAsync();

    partial void OnTextSizeChanged(float value) => _ = RedrawAsync();

    [RelayCommand]
    private void StartText()
    {
        if (!CanStamp || IsWriting)
        {
            return;
        }

        StopMarking();
        RestorePlaced();
        ActiveStamp = null;
        _placedAt = null;
        IsAddingText = true;
    }

    private int _placeVersion;

    private async Task RedrawAsync()
    {
        if ((IsAddingText || IsPlacingImage) && _placedAt is { } at)
        {
            await PlaceAsync(at.Page, at.X, at.Y);
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StampHint))]
    [NotifyCanExecuteChangedFor(nameof(ApplyStampCommand))]
    public partial bool HasPlacedStamp { get; set; }

    public string? StampHint => IsAddingText
        ? (HasPlacedStamp ? T("Text gesetzt – ein Klick an eine andere Stelle verschiebt ihn.") : T("Klicken Sie auf die Stelle, an der der Text beginnt, und schreiben Sie ihn ins Feld."))
        : ActiveStamp is not { } stamp ? null
        : HasPlacedStamp ? F("Stempel «{0}» gesetzt – ein Klick an eine andere Stelle verschiebt ihn.", stamp.Text)
        : F("Klicken Sie auf die Stelle, an die der Stempel «{0}» kommt.", stamp.Text);

    /// <summary>Stamped (and kept): saving, answering and forwarding use the stamped PDF.</summary>
    [ObservableProperty]
    public partial bool IsStamped { get; set; }

    /// <summary>Opened by a quick action: the buttons say "Weiter" and "Abbrechen".</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ApplyLabel), nameof(CancelLabel), nameof(CanEdit), nameof(ShowsApply))]
    public partial bool IsForAction { get; set; }

    public string ApplyLabel => IsForAction ? T("Weiter") : T("Übernehmen");

    public string CancelLabel => IsForAction ? T("Aktion abbrechen") : IsAddingText ? T("Verwerfen") : T("Abbrechen");

    /// <summary>Something to confirm: own text, or the stamp of a quick action. A stamp set by hand is kept with the click.</summary>
    public bool ShowsApply => IsAddingText || IsForAction;

    private byte[]? _placed;
    private (PreviewPage Page, Bitmap Original)? _placedOn;
    private TaskCompletionSource<byte[]?>? _forAction;

    [RelayCommand]
    private void StartStamp(PdfStamp? stamp)
    {
        if (stamp is null || !CanStamp || IsWriting)
        {
            return;
        }

        StopMarking();
        RestorePlaced();
        _placedAt = null;
        StampPicture = Infrastructure.StampImages.FromStored(stamp.Image);
        StampBitmap = StampPicture is null ? null : Infrastructure.StampImages.ToBitmap(StampPicture);
        if (stamp.IsImage)
        {
            StampWidth = _stampWidths.GetValueOrDefault(stamp.Id, stamp.Width);
        }

        IsAddingText = false;
        ActiveStamp = stamp;
        _ = LoadStampNameAsync();
    }

    // The width last used for a picture in this preview: undone and set again, it keeps its size.
    private readonly Dictionary<Guid, double> _stampWidths = [];

    private string? _stampName;

    private async Task LoadStampNameAsync() => _stampName = _actions is null ? null : await _actions.GetStampNameAsync();

    /// <summary>The lines under the stamp's title as they will be written (name, date), for the preview at the mouse.</summary>
    public IReadOnlyList<string> PreviewLines(PdfStamp stamp)
    {
        ArgumentNullException.ThrowIfNull(stamp);
        return stamp.Lines(_stampName, DateTime.Now);
    }

    /// <summary>A click on a page while stamping (position as share of the page's width and height, from top left).</summary>
    public async Task PlaceAsync(PreviewPage page, double x, double y)
    {
        if (_data is not { } data)
        {
            return;
        }

        Func<byte[]> edit;
        Func<bool> stillWanted;
        if (IsAddingText)
        {
            _placedAt = (page, x, y);
            if (string.IsNullOrWhiteSpace(TextContent))
            {
                RestorePlaced(); // the position is kept; the text follows as it is typed
                return;
            }

            var mark = new PdfTextMark(page.Index, x, y, TextContent, TextColor, TextSize);
            var version = ++_placeVersion;
            edit = () => PdfPages.AddText(data, mark);
            stillWanted = () => IsAddingText && version == _placeVersion;
        }
        else if (ActiveStamp is { IsImage: true } image)
        {
            if (StampPicture is not { } picture)
            {
                return;
            }

            _placedAt = (page, x, y);
            var mark = new PdfImageMark(page.Index, x, y, picture.Pixels, picture.Width, picture.Height, StampPoints);
            var version = ++_placeVersion;
            edit = () => PdfPages.AddImage(data, mark);
            stillWanted = () => ActiveStamp == image && version == _placeVersion;
        }
        else if (ActiveStamp is { } stamp)
        {
            var name = _actions is null ? null : await _actions.GetStampNameAsync();
            var mark = new PdfStampMark(page.Index, x, y, stamp.Text, stamp.Lines(name, DateTime.Now), stamp.Color);
            edit = () => PdfPages.Stamp(data, mark);
            stillWanted = () => ActiveStamp == stamp;
        }
        else
        {
            return;
        }

        try
        {
            var (stamped, rendered) = await Task.Run(() =>
            {
                var result = edit();
                return (result, PdfPages.Render(result, page.Index, 1, PdfWidth).Pages[0]);
            });
            if (!stillWanted())
            {
                return; // cancelled or changed meanwhile
            }

            RestorePlaced();
            _placedOn = (page, page.Image);
            page.Image = ToBitmap(rendered);
            _placed = stamped;
            HasPlacedStamp = true;
            if (ActiveStamp is { } set && _forAction is null)
            {
                _stampWidths[set.Id] = StampWidth;
                ApplyStamp();
                IsForAction = false;
            }
        }
        catch (PdfPreviewException)
        {
            Problem = T("In dieses PDF kann kein Stempel gesetzt werden.");
        }
    }

    [RelayCommand(CanExecute = nameof(HasPlacedStamp))]
    private void ApplyStamp()
    {
        if (_placed is null || _placedOn is not { } on)
        {
            return;
        }

        Remember(on.Page);
        on.Page.Text = null; // there may be more text on it now
        _data = _placed;
        _ = ReadTextAsync(on.Page);
        _placed = null;
        _placedOn = null; // the page keeps the stamped picture
        HasPlacedStamp = false;
        ActiveStamp = null;
        IsAddingText = false;
        TextContent = string.Empty;
        _placedAt = null;
        IsStamped = true;
        _forAction?.TrySetResult(_data);
        _forAction = null;
    }

    [RelayCommand]
    private void CancelStamp()
    {
        RestorePlaced();
        ActiveStamp = null;
        IsAddingText = false;
        _placedAt = null;
        _forAction?.TrySetResult(null);
        _forAction = null;
    }

    private void RestorePlaced()
    {
        if (_placedOn is { } placed)
        {
            placed.Page.Image = placed.Original;
        }

        _placedOn = null;
        _placed = null;
        HasPlacedStamp = false;
    }

    /// <summary>A quick action's step: the stamp is ready to place; the stamped PDF, or null when the action is cancelled.</summary>
    public Task<byte[]?> StampForActionAsync(PdfStamp stamp)
    {
        if (!CanStamp)
        {
            return Task.FromResult<byte[]?>(null);
        }

        IsForAction = true;
        _forAction = new TaskCompletionSource<byte[]?>();
        StartStamp(stamp);
        return _forAction.Task;
    }

    /// <summary>"Speichern": the stamped PDF, else the attachment as it came.</summary>
    [RelayCommand]
    private async Task SaveAsync()
    {
        if (IsStamped && _data is { } data)
        {
            await Attachment.SaveContentAsync(data);
        }
        else
        {
            await Attachment.SaveCommand.ExecuteAsync(null);
        }
    }

    [RelayCommand]
    private Task ReplyWithAsync() => RespondAsync(QuickActionStepKind.Reply);

    [RelayCommand]
    private Task ForwardWithAsync() => RespondAsync(QuickActionStepKind.Forward);

    private Task RespondAsync(QuickActionStepKind kind) =>
        _actions is not null && _data is { } data ? _actions.RespondWithAsync(Attachment, data, kind) : Task.CompletedTask;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    /// <summary>Why there is no (complete) preview.</summary>
    [ObservableProperty]
    public partial string? Problem { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(MorePagesCommand))]
    public partial bool HasMorePages { get; set; }

    [ObservableProperty]
    public partial string? PageInfo { get; set; }

    private async Task ShowMessageAsync()
    {
        var message = Attachment.Entity is MimeKit.MessagePart { Message: { } attached } ? attached : null;
        if (message is null && await Attachment.ReadAsync() is { } data)
        {
            try
            {
                message = await Task.Run(() => MimeKit.MimeMessage.Load(new MemoryStream(data)));
            }
            catch (FormatException)
            {
                message = null;
            }
        }

        if (message is null || _showMessage is null)
        {
            Problem = T("Die Nachricht kann nicht angezeigt werden. Bitte öffnen oder speichern.");
            return;
        }

        Message = _showMessage(message);
    }

    public async Task LoadAsync()
    {
        IsBusy = true;
        try
        {
            if (Attachment.PreviewKind == AttachmentPreviewKind.Message)
            {
                await ShowMessageAsync();
                return;
            }

            _data ??= await Attachment.ReadAsync();
            if (_data is null)
            {
                Problem = T("Der Anhang ist zu gross für die Vorschau. Bitte öffnen oder speichern.");
            }
            else if (Attachment.PreviewKind == AttachmentPreviewKind.Calendar)
            {
                await ShowEventsAsync(_data);
            }
            else if (Attachment.PreviewKind == AttachmentPreviewKind.Image)
            {
                var data = _data;
                var image = await Task.Run(() => DecodeImage(data));
                if (image is null)
                {
                    Problem = T("Das Bild kann nicht angezeigt werden. Bitte öffnen oder speichern.");
                }
                else
                {
                    Pages.Add(new PreviewPage(0, image));
                }
            }
            else
            {
                await RenderPagesAsync();
                if (_actions is not null)
                {
                    foreach (var stamp in await _actions.GetStampsAsync())
                    {
                        Stamps.Add(stamp);
                    }
                }
            }
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(CanStamp));
            OnPropertyChanged(nameof(CanEdit));
        }
    }

    // ── .ics: the events listed, importable into a calendar (the mail's account's default one suggested) ──

    private IReadOnlyList<Neruna.Core.Calendar.ImportedEvent> _events = [];

    public ObservableCollection<CalendarPreviewItem> Events { get; } = [];

    public bool ShowsEvents => Events.Count > 0;

    /// <summary>Sideways for zoomed pages; events wrap to the pane's width.</summary>
    public Avalonia.Controls.Primitives.ScrollBarVisibility HorizontalScroll =>
        ShowsEvents ? Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled : Avalonia.Controls.Primitives.ScrollBarVisibility.Auto;

    /// <summary>"3 Termine" above the list.</summary>
    [ObservableProperty]
    public partial string? EventsTitle { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<Neruna.Core.Calendar.CalendarInfo> ImportCalendars { get; set; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ImportEventsCommand))]
    public partial Neruna.Core.Calendar.CalendarInfo? ImportCalendar { get; set; }

    public bool CanImportEvents => _actions is not null;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ImportEventsCommand))]
    public partial bool IsImporting { get; set; }

    /// <summary>"1 Termin(e) importiert." or what went wrong.</summary>
    [ObservableProperty]
    public partial string? ImportStatus { get; set; }

    [ObservableProperty]
    public partial bool ImportFailed { get; set; }

    private async Task ShowEventsAsync(byte[] data)
    {
        try
        {
            var text = System.Text.Encoding.UTF8.GetString(data);
            (_events, var items) = await Task.Run(() =>
            {
                var events = Neruna.Core.Calendar.CalendarImport.Read(text);
                return (events, events.Select(Describe).ToList());
            });
            foreach (var item in items)
            {
                Events.Add(item);
            }

            EventsTitle = F("{0} Termin(e)", Events.Count);
            OnPropertyChanged(nameof(ShowsEvents));
            OnPropertyChanged(nameof(HorizontalScroll));
        }
        catch (FormatException)
        {
            Problem = T("Die Datei enthält keine Termine im iCalendar-Format (.ics).");
            return;
        }

        if (_actions is not null)
        {
            try
            {
                ImportCalendars = await _actions.ImportCalendarsAsync();
                ImportCalendar = ImportCalendars.FirstOrDefault();
                if (ImportCalendars.Count == 0)
                {
                    ImportStatus = T("Kein Kalender vorhanden, in den Termine gespeichert werden können.");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ImportStatus = T("Die Kalender konnten nicht gelesen werden: ") + ex.Message;
                ImportFailed = true;
            }
        }
    }

    private static CalendarPreviewItem Describe(Neruna.Core.Calendar.ImportedEvent imported)
    {
        try
        {
            var draft = Neruna.Core.Calendar.EventDraft.FromICalendar(imported.ICalendarData);
            var repeats = draft.Recurrence switch
            {
                Neruna.Core.Calendar.RecurrenceKind.None => null,
                Neruna.Core.Calendar.RecurrenceKind.Daily => T("Wiederholt sich täglich"),
                Neruna.Core.Calendar.RecurrenceKind.Weekly => T("Wiederholt sich wöchentlich"),
                Neruna.Core.Calendar.RecurrenceKind.Monthly => T("Wiederholt sich monatlich"),
                Neruna.Core.Calendar.RecurrenceKind.Yearly => T("Wiederholt sich jährlich"),
                _ => T("Wiederholt sich"),
            };
            var description = draft.Description?.Trim();
            if (description is { Length: > 400 })
            {
                description = description[..399] + "…";
            }

            return new CalendarPreviewItem(draft.Summary.Length > 0 ? draft.Summary : T("(ohne Titel)"), Neruna.Core.Calendar.EventSummaryText.When(draft),
                draft.Location?.Trim(), repeats, description);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException)
        {
            return new CalendarPreviewItem(imported.Summary.Length > 0 ? imported.Summary : T("(ohne Titel)"), string.Empty, null, null, null);
        }
    }

    [RelayCommand(CanExecute = nameof(CanImport))]
    private async Task ImportEventsAsync()
    {
        if (_actions is null || ImportCalendar is not { } target)
        {
            return;
        }

        IsImporting = true;
        ImportFailed = false;
        ImportStatus = null;
        try
        {
            var result = await _actions.ImportEventsAsync(target, _events);
            var message = result.Updated > 0
                ? F("{0} Termin(e) importiert, {1} aktualisiert.", result.Added, result.Updated)
                : F("{0} Termin(e) importiert.", result.Added);
            ImportFailed = result.Failed > 0;
            ImportStatus = result.Failed > 0
                ? message + " " + F("{0} konnten nicht gespeichert werden: {1}", result.Failed, result.FirstError ?? string.Empty)
                : message + " " + F("Im Kalender «{0}».", target.Name);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ImportFailed = true;
            ImportStatus = T("Import fehlgeschlagen: ") + ex.Message;
        }
        finally
        {
            IsImporting = false;
        }
    }

    private bool CanImport() => !IsImporting && ImportCalendar is not null && _events.Count > 0;

    [RelayCommand(CanExecute = nameof(HasMorePages))]
    private async Task MorePagesAsync()
    {
        IsBusy = true;
        try
        {
            await RenderPagesAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Close()
    {
        CancelStamp();
        _close();
    }

    private async Task RenderPagesAsync()
    {
        if (_data is not { } data)
        {
            return;
        }

        var first = Pages.Count;
        try
        {
            var rendering = await Task.Run(() => PdfPages.Render(data, first, PageBatch, PdfWidth));
            _pageCount = rendering.PageCount;
            foreach (var page in rendering.Pages)
            {
                Pages.Add(new PreviewPage(Pages.Count, ToBitmap(page), page.PointWidth));
            }
        }
        catch (PdfPreviewException ex)
        {
            Problem = ex.Problem switch
            {
                PdfPreviewProblem.Password => T("Das PDF ist mit einem Passwort geschützt. Bitte öffnen oder speichern."),
                PdfPreviewProblem.Unavailable => T("Die PDF-Vorschau ist auf diesem System nicht verfügbar. Bitte öffnen oder speichern."),
                PdfPreviewProblem.XfaForm => T("Dieses PDF ist ein dynamisches Formular (XFA), das nur bestimmte PDF-Programme anzeigen (z. B. Adobe Acrobat Reader). Bitte öffnen oder speichern."),
                _ => T("Das PDF kann nicht angezeigt werden. Bitte öffnen oder speichern."),
            };
        }

        HasMorePages = Pages.Count < _pageCount;
        PageInfo = _pageCount == 0 ? null
            : HasMorePages ? F("Seiten 1–{0} von {1}", Pages.Count, _pageCount)
            : _pageCount == 1 ? T("1 Seite") : F("{0} Seiten", _pageCount);
    }

    private static WriteableBitmap ToBitmap(PdfPageImage page)
    {
        var bitmap = new WriteableBitmap(new PixelSize(page.Width, page.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using var target = bitmap.Lock();
        for (var y = 0; y < page.Height; y++)
        {
            System.Runtime.InteropServices.Marshal.Copy(page.Pixels, y * page.Stride, target.Address + (y * target.RowBytes), page.Width * 4);
        }

        return bitmap;
    }

    private static Bitmap? DecodeImage(byte[] data)
    {
        try
        {
            using var stream = new MemoryStream(data);
            var image = new Bitmap(stream);
            if (image.PixelSize.Width <= MaxImageWidth)
            {
                return image;
            }

            // Camera pictures: full resolution only costs memory here.
            image.Dispose();
            stream.Position = 0;
            return Bitmap.DecodeToWidth(stream, MaxImageWidth, BitmapInterpolationMode.HighQuality);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException or IOException)
        {
            return null;
        }
    }
}
