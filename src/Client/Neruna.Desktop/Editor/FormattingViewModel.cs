using System.Globalization;
using System.Text.Json;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Neruna.Desktop.Infrastructure;
using Neruna.Desktop.ViewModels;
using Neruna.Core.Mail;
using static Neruna.Core.Localization.Texts;

namespace Neruna.Desktop.Editor;

/// <summary>
/// The formatting toolbar for an <see cref="IHtmlEditor"/> (compose and signature editor): sends commands to the editor
/// and mirrors the formatting at the caret.
/// </summary>
internal sealed partial class FormattingViewModel(IFileService files) : ViewModelBase
{
    public static readonly IReadOnlyList<string> TextColors =
    [
        "#000000", "#FFFFFF", "#E7E6E6", "#44546A", "#4472C4", "#ED7D31", "#A5A5A5", "#FFC000", "#5B9BD5", "#70AD47",
        "#7F7F7F", "#F2F2F2", "#AEAAAA", "#D6DCE4", "#D9E2F3", "#FBE5D5", "#EDEDED", "#FFF2CC", "#DEEBF6", "#E2EFD9",
        "#595959", "#D8D8D8", "#757070", "#ADB9CA", "#B4C6E7", "#F7CBAC", "#DBDBDB", "#FFE598", "#BDD7EE", "#C5E0B3",
        "#262626", "#BFBFBF", "#3A3838", "#323F4F", "#2F5496", "#C55A11", "#7B7B7B", "#BF9000", "#2E75B5", "#538135",
        "#C00000", "#FF0000", "#FFC000", "#FFFF00", "#92D050", "#00B050", "#00B0F0", "#0070C0", "#002060", "#7030A0",
    ];

    public static readonly IReadOnlyList<string> HighlightColors =
    [
        "#FFFF00", "#00FF00", "#00FFFF", "#FF00FF", "#0000FF", "#FF0000", "#000080", "#008080",
        "#008000", "#800080", "#800000", "#808000", "#808080", "#C0C0C0", "#000000",
    ];

    private const string DefaultTextColor = "#000000"; // a mail's text color (editor.html)

    private IHtmlEditor? _editor;
    private bool _applyingState;

    /// <summary>Raised with a user-facing message, e.g. when an image is too large.</summary>
    public event EventHandler<string>? Problem;

    [ObservableProperty]
    public partial FontChoice? SelectedFont { get; set; }

    /// <summary>Shown when the font at the caret is not in the list (e.g. from a quoted mail).</summary>
    [ObservableProperty]
    public partial string CurrentFontName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial double? SelectedSize { get; set; }

    [ObservableProperty]
    public partial string CurrentSizeText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsBold { get; set; }

    [ObservableProperty]
    public partial bool IsItalic { get; set; }

    [ObservableProperty]
    public partial bool IsUnderline { get; set; }

    [ObservableProperty]
    public partial bool IsStrikethrough { get; set; }

    [ObservableProperty]
    public partial bool IsBulletList { get; set; }

    [ObservableProperty]
    public partial bool IsNumberedList { get; set; }

    [ObservableProperty]
    public partial bool IsChecklist { get; set; }

    /// <summary>The caret is in a quote ("Zitat").</summary>
    [ObservableProperty]
    public partial bool IsQuote { get; set; }

    /// <summary>Something to undo in the text (Rückgängig shown disabled otherwise).</summary>
    [ObservableProperty]
    public partial bool CanUndo { get; set; }

    [ObservableProperty]
    public partial bool CanRedo { get; set; }

    /// <summary>The checklist button (notes; a mail shows a checklist as a bulleted list).</summary>
    public bool ShowChecklist { get; init; }

    /// <summary>Last color applied with the "A" button, shown as its underline (as in word processors).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTextColorOn))]
    public partial string LastTextColor { get; set; } = "#C00000";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHighlightOn))]
    public partial string LastHighlightColor { get; set; } = "#FFFF00";

    // The colors at the caret; no highlight: empty.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTextColorOn))]
    private partial string CurrentTextColor { get; set; } = DefaultTextColor;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHighlightOn))]
    private partial string CurrentHighlight { get; set; } = string.Empty;

    /// <summary>The text at the caret has the button's color: the button is shown pressed, a click goes back to black.</summary>
    public bool IsTextColorOn => string.Equals(CurrentTextColor, LastTextColor, StringComparison.OrdinalIgnoreCase);

    public bool IsHighlightOn => string.Equals(CurrentHighlight, LastHighlightColor, StringComparison.OrdinalIgnoreCase);

    [ObservableProperty]
    public partial string LinkUrl { get; set; } = string.Empty;

    /// <summary>False when no WebView is available: the toolbar is hidden and the text is plain.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPlainTextFallback))]
    public partial bool IsRichText { get; set; } = true;

    /// <summary>The note "Formatierung nicht verfügbar" – not when plain text was chosen (Einstellungen → Schreiben).</summary>
    public bool IsPlainTextFallback => !IsRichText && !HtmlEditor.PlainTextOnly;

    public IHtmlEditor? Editor => _editor;

    /// <summary>Connects the toolbar to an editor and loads the content with the given default font.</summary>
    public static IReadOnlyList<SpellLanguage> SpellLanguageChoices => SpellLanguages.All;

    public static bool CanChooseSpellLanguage => SpellLanguages.CanChoose;

    /// <summary>The spell check of this text: the default from Einstellungen → Schreiben, switched here for one mail.</summary>
    [ObservableProperty]
    public partial SpellLanguage SpellLanguage { get; set; } = SpellLanguages.Find(HtmlEditor.DefaultSpellLanguage);

    partial void OnSpellLanguageChanged(SpellLanguage value)
    {
        if (value is not null && _editor is { } editor)
        {
            _ = editor.SetSpellLanguageAsync(value.Code);
        }
    }

    public void Attach(IHtmlEditor editor, string html, string font, double sizePt, string placeholder)
    {
        ArgumentNullException.ThrowIfNull(editor);
        _editor = editor;
        _ = editor.SetSpellLanguageAsync(SpellLanguage.Code); // e.g. a popped-out draft: the language it had
        if (_wired.Add(editor)) // the same editor again (its view back on screen): its events are already wired
        {
            Wire(editor);
        }

        IsRichText = !editor.IsPlainText;
        ApplyState(new EditorState(false, false, false, false, false, false, font, sizePt, "#000000", CanUndo: !IsRichText, CanRedo: !IsRichText));
        editor.Load(html, font, sizePt, placeholder);
    }

    private readonly HashSet<IHtmlEditor> _wired = [];

    private void Wire(IHtmlEditor editor)
    {
        editor.StateChanged += (_, state) => ApplyState(state);
        editor.ImagePasted += async (_, dataUrl) =>
        {
            // "data:image/png;base64,…" from the clipboard: the same checks as a picture from a file.
            var comma = dataUrl.IndexOf(',', StringComparison.Ordinal);
            try
            {
                await InsertImageDataAsync(Convert.FromBase64String(dataUrl[(comma + 1)..]), T("Bild aus der Zwischenablage"));
            }
            catch (FormatException)
            {
                Problem?.Invoke(this, T("Das Bild aus der Zwischenablage konnte nicht gelesen werden."));
            }
        };
        editor.ModeChanged += (_, rich) =>
        {
            IsRichText = rich;
            if (!rich)
            {
                CanUndo = CanRedo = true; // the plain-text box keeps its own history
            }
        };
    }

    public Task RunAsync(string script) => _editor?.RunAsync(script) ?? Task.CompletedTask;

    /// <summary>
    /// A formatting from the toolbar: the keyboard goes back into the text first, so one can write on at the same place
    /// (a color, font or "bold" at the caret holds for what is typed next). Posted: a palette or list that closes with
    /// the click would otherwise take the focus back to its button.
    /// </summary>
    private Task ApplyAsync(string script) => Dispatcher.UIThread.InvokeAsync(async () =>
    {
        ReturnToText();
        await RunAsync(script);
    }, DispatcherPriority.Background);

    /// <summary>The keyboard back into the text, the caret where it was.</summary>
    public void ReturnToText() => _editor?.FocusEditor();

    public static string Js(string value) => JsonSerializer.Serialize(value);

    [RelayCommand]
    private Task Format(string command) => ApplyAsync($"neruna.exec({Js(command)})");

    [RelayCommand]
    private Task ApplyTextColor(string color)
    {
        if (color != DefaultTextColor) // black is "off": the button keeps its color
        {
            LastTextColor = color;
        }

        return ApplyAsync($"neruna.color({Js(color)})");
    }

    /// <summary>The "A" button: its color on, or back to black.</summary>
    [RelayCommand]
    private Task ToggleTextColor() => ApplyTextColor(IsTextColorOn ? DefaultTextColor : LastTextColor);

    [RelayCommand]
    private Task ToggleHighlight() => ApplyHighlight(IsHighlightOn ? null : LastHighlightColor);

    [RelayCommand]
    private Task ApplyHighlight(string? color)
    {
        if (color is not null)
        {
            LastHighlightColor = color;
        }

        return ApplyAsync($"neruna.highlight({Js(color ?? "transparent")})");
    }

    /// <summary>Links the selected text; "neruna.org" gets its https:// by itself. The field is empty again afterwards.</summary>
    [RelayCommand]
    private Task InsertLink()
    {
        // Also a phone number (tel:+41…), e.g. in a signature: a click in the mail dials it.
        if (WebLink.Normalize(LinkUrl) is not { } url)
        {
            return Task.CompletedTask;
        }

        LinkUrl = string.Empty;
        return ApplyAsync($"neruna.link({Js(url)})");
    }

    /// <summary>Embeds a picture (e.g. a logo) as data: URI; it is sent as embedded attachment.</summary>
    [RelayCommand]
    private async Task InsertImageAsync()
    {
        foreach (var path in await files.PickFilesAsync(T("Bild einfügen")))
        {
            var name = Path.GetFileName(path);
            if (new FileInfo(path).Length > MaxReadBytes)
            {
                Problem?.Invoke(this, F("«{0}» ist zu gross für ein Bild in einer Mail.", name));
                continue;
            }

            await InsertImageDataAsync(await File.ReadAllBytesAsync(path), name);
        }
    }

    // Even a 4K bitmap is far below this; anything larger is no picture for a mail.
    private const long MaxReadBytes = 64 * 1024 * 1024;

    /// <summary>
    /// Inserts a picture from a file or the clipboard. A large one (wider than a mail, heavy, or a format like BMP)
    /// is offered shrunk to a sensible width as PNG; kept as it is only where that is reasonable.
    /// </summary>
    public async Task InsertImageDataAsync(byte[] data, string name)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (await Task.Run(() => InsertedImages.Inspect(data)) is not { } info)
        {
            Problem?.Invoke(this, F("«{0}» ist kein unterstütztes Bild (PNG, JPG, GIF, WebP, BMP).", name));
            return;
        }

        var mimeType = info.MimeType;
        if (info.IsLarge)
        {
            var choices = new List<(string, ImageChoice, bool)> { (F("Auf {0} Pixel verkleinern (PNG)", InsertedImages.SuggestedWidth), ImageChoice.Shrink, true) };
            if (info.CanKeep)
            {
                choices.Add((T("Original verwenden"), ImageChoice.Keep, false));
            }

            choices.Add((T("Abbrechen"), ImageChoice.Cancel, false));
            var choice = await Views.ChoiceDialog.ShowInFrontAsync(T("Grosses Bild"),
                F("«{0}» ist {1} × {2} Pixel und {3} gross. Für eine Signatur oder Mail genügen {4} Pixel Breite – jede Mail würde sonst unnötig gross.",
                    name, info.Width, info.Height, InsertedImages.SizeText(info.Bytes), InsertedImages.SuggestedWidth),
                [.. choices]);
            if (choice == ImageChoice.Cancel)
            {
                return;
            }

            if (choice == ImageChoice.Shrink)
            {
                data = await Task.Run(() => InsertedImages.ShrinkToPng(data, InsertedImages.SuggestedWidth));
                mimeType = "image/png";
            }
        }

        await ApplyAsync($"neruna.insertImage({Js($"data:{mimeType};base64,{Convert.ToBase64String(data)}")})");
    }

    private enum ImageChoice
    {
        Shrink,
        Keep,
        Cancel,
    }

    partial void OnSelectedFontChanged(FontChoice? value)
    {
        if (!_applyingState && value is { IsFont: true })
        {
            CurrentFontName = value.Name;
            _ = ApplyAsync($"neruna.font({Js(value.Name)})");
        }
    }

    partial void OnSelectedSizeChanged(double? value)
    {
        if (!_applyingState && value is { } size)
        {
            CurrentSizeText = size.ToString(CultureInfo.CurrentCulture);
            _ = ApplyAsync($"neruna.size({size.ToString(CultureInfo.InvariantCulture)})");
        }
    }

    // Moving the caret updates the toolbar without sending the values back to the editor.
    private void ApplyState(EditorState state)
    {
        _applyingState = true;
        try
        {
            IsBold = state.Bold;
            IsItalic = state.Italic;
            IsUnderline = state.Underline;
            IsStrikethrough = state.Strikethrough;
            IsBulletList = state.BulletList;
            IsNumberedList = state.NumberedList;
            IsChecklist = state.Checklist;
            IsQuote = state.Quote;
            CanUndo = state.CanUndo;
            CanRedo = state.CanRedo;
            CurrentTextColor = state.Color;
            CurrentHighlight = state.Highlight;
            SelectedFont = FontCatalog.Find(state.Font);
            CurrentFontName = state.Font;
            SelectedSize = FontCatalog.Sizes.Contains(state.Size) ? state.Size : null;
            CurrentSizeText = state.Size > 0 ? state.Size.ToString(CultureInfo.CurrentCulture) + " pt" : string.Empty;
        }
        finally
        {
            _applyingState = false;
        }
    }
}
