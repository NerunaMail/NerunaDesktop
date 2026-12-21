using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using Neruna.Core.Mail;
using Neruna.Desktop.Infrastructure;

namespace Neruna.Desktop.Editor;

/// <summary>Formatting at the caret, reported by the editor for the toolbar.</summary>
internal sealed record EditorState(
    bool Bold,
    bool Italic,
    bool Underline,
    bool Strikethrough,
    bool BulletList,
    bool NumberedList,
    string Font,
    double Size,
    string Color,
    bool Checklist = false,
    bool CanUndo = true,
    bool CanRedo = true,
    string Highlight = "",
    bool Quote = false);

/// <summary>What the compose view model needs from the editor, independent of how it is implemented.</summary>
internal interface IHtmlEditor
{
    event EventHandler<EditorState>? StateChanged;

    event EventHandler? SendRequested;

    /// <summary>Ctrl+S inside the editor (the web view keeps the key from the window).</summary>
    event EventHandler? SaveRequested;

    /// <summary>The user changed the text (typing, pasting, formatting) – not raised when content is loaded.</summary>
    event EventHandler? ContentChanged;

    /// <summary>A picture was pasted (as data: URL); it is inserted after the size check (<see cref="FormattingViewModel.InsertImageDataAsync"/>).</summary>
    event EventHandler<string>? ImagePasted;

    /// <summary>Raised once it is clear whether formatting is available (true) or the plain-text fallback is used (false).</summary>
    event EventHandler<bool>? ModeChanged;

    /// <summary>Files were dropped into the text (with their paths).</summary>
    event EventHandler<EditorFileDrop>? FilesDropped;

    /// <summary>A file was dropped whose path the WebView does not tell: only attaching is possible.</summary>
    event EventHandler<EditorFileData>? FileDataDropped;

    /// <summary>Like <see cref="InsertAsync"/>, but where files were last dropped.</summary>
    Task InsertAtDropAsync(string html, string text);

    /// <summary>False while loading and when the plain-text fallback is in use.</summary>
    bool IsRich { get; }

    /// <summary>True once the plain-text fallback has replaced the WebView.</summary>
    bool IsPlainText { get; }

    void Load(string html, string font, double sizePt, string placeholder);

    /// <summary>The formatted body, or null in plain-text fallback mode (then use <see cref="GetPlainText"/>).</summary>
    Task<string?> GetHtmlAsync();

    /// <summary>Like <see cref="GetHtmlAsync"/>, but without the default-font wrapper.</summary>
    Task<string?> GetBodyHtmlAsync();

    /// <summary>
    /// The body as last reported by the page (a moment after each change), without asking it – still there when the
    /// page is gone. Null before the first change.
    /// </summary>
    string? LastHtml { get; }

    string GetPlainText();

    Task RunAsync(string script);

    /// <summary>"Rückgängig" / "Wiederherstellen" in the text (the page's own undo history, or the plain-text box's).</summary>
    Task UndoAsync(bool redo);

    /// <summary>Inserts at the caret without replacing anything: <paramref name="html"/> when formatting is available,
    /// otherwise <paramref name="text"/> in the plain-text box.</summary>
    Task InsertAsync(string html, string text);

    /// <summary>Text template shortcuts: typing "key::" replaces it with the template (html; text in plain mode).</summary>
    void SetShortcuts(IReadOnlyDictionary<string, (string Html, string Text)> shortcuts);

    /// <summary>"- " and "1. " at the start of a line become a bulleted or numbered list (Einstellungen → Schreiben).</summary>
    void SetAutoLists(bool enabled);

    /// <summary>Space after a paragraph (Enter) in lines, also in the sent mail (Einstellungen → Schreiben).</summary>
    void SetParagraphSpacing(double lines);

    /// <param name="caret">Where the caret goes, from <see cref="GetCaretAsync"/>; -1: where it was, or the start.</param>
    void FocusEditor(int caret = -1);

    /// <summary>The caret as a character offset in the text, -1 without one (carried over by "Loslösen").</summary>
    Task<int> GetCaretAsync();

    /// <summary>The language of the spell check (null: the system's); the editor starts again with it, keeping the text.</summary>
    Task SetSpellLanguageAsync(string? code);

    /// <summary>For the AI: the own text (above signature and quote), the quoted message and the marked text.</summary>
    Task<EditorTexts> GetTextsAsync();

    /// <summary>Replaces the marked text (<paramref name="selectionOnly"/>) or the own text; Ctrl+Z undoes it.</summary>
    /// <returns>False when there was nothing marked to replace.</returns>
    Task<bool> ReplaceTextAsync(string html, string text, bool selectionOnly);
}

/// <summary>
/// Files dragged into the text from outside, with their paths. <paramref name="Link"/>: Ctrl was held (insert links);
/// <paramref name="Ask"/>: dragged with the right mouse button (ask what to do); <paramref name="Position"/> in the editor.
/// </summary>
internal sealed record EditorFileDrop(IReadOnlyList<string> Paths, bool Link, bool Ask, Avalonia.Point Position);

/// <summary>A dropped file without a path (only its content is known): <paramref name="Data"/> null if it was too large or unreadable.</summary>
internal sealed record EditorFileData(string Name, byte[]? Data, bool TooLarge);

/// <param name="Own">What the user wrote: everything above the signature and the quoted message.</param>
/// <param name="Quote">The quoted message of a reply or forward (empty for a new mail).</param>
/// <param name="Selection">The marked text, or empty.</param>
internal sealed record EditorTexts(string Own, string Quote, string Selection);

/// <summary>
/// HTML mail editor: <c>editor.html</c> (contenteditable) in the system WebView – WebView2 on Windows,
/// WebKit on macOS/Linux. Falls back to a plain text box where no WebView is available, so composing never breaks.
/// The page can never navigate away or open windows; links in quoted mails are inert.
/// </summary>
internal sealed class HtmlEditor : UserControl, IHtmlEditor
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(12);
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    private static readonly Lazy<string> EditorPage = new(() =>
    {
        using var stream = typeof(HtmlEditor).Assembly.GetManifestResourceStream("Neruna.Desktop.Editor.editor.html")
                           ?? throw new InvalidOperationException("editor.html resource missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    private readonly Panel _host = new();
    private NativeWebView? _web;
    private TextBox? _fallback;

    // Loading content is no user change: TextChanged may arrive later, so compare with what was loaded.
    private string? _loadedText;
    private bool _ready;
    private bool _navigated;
    private (string Html, string Font, double Size, string Placeholder)? _content;

    /// <summary>Einstellungen → Schreiben: the language new editors check (null: the system's).</summary>
    public static string? DefaultSpellLanguage { get; set; }

    // WebView2 environments are per language: a language needs its own data folder, the browser refuses a second set
    // of options for the same one (the reading pane keeps the default folder).
    public static string WebViewDataFolder { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NerunaData", "WebView2");

    private string? _spellLanguage = DefaultSpellLanguage;

    public HtmlEditor()
    {
        ActualThemeVariantChanged += (_, _) => _ = ApplyThemeAsync();
        Content = _host;
        Focusable = true;
    }

    /// <summary>Moves keyboard focus into the text when <paramref name="e"/> is Tab (without modifiers); for the field before the editor.</summary>
    public void TabIntoFromPreviousField(KeyEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (e.Key == Key.Tab && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = true;
            FocusEditor();
        }
    }

    // Reaching the control by keyboard navigation puts the caret into the text, not onto the frame.
    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        if (ReferenceEquals(e.Source, this))
        {
            FocusEditor();
        }
    }

    public event EventHandler<EditorState>? StateChanged;

    public event EventHandler? SendRequested;

    public event EventHandler? SaveRequested;

    /// <summary>Shift+Tab outside a list (or indented paragraph): the field before the text should take the focus.</summary>
    public event EventHandler? FocusBackRequested;

    public event EventHandler? ContentChanged;

    public event EventHandler<string>? ImagePasted;

    public event EventHandler<bool>? ModeChanged;

    public event EventHandler<EditorFileDrop>? FilesDropped;

    public event EventHandler<EditorFileData>? FileDataDropped;

    /// <summary>Largest file attached from its content alone (where the WebView tells no path).</summary>
    private const long MaxDroppedBytes = 50L * 1024 * 1024;

    // Windows: the WebView2 wrapper that receives dropped files with their paths (a WebView2Files).
    private object? _nativeFiles;

    // The right mouse button was held during the current drag.
    private bool _secondaryDrag;

    public async Task InsertAtDropAsync(string html, string text)
    {
        if (_fallback is not null || _web is null)
        {
            await InsertAsync(html, text);
            return;
        }

        await RunAsync($"neruna.insertAtDrop({FormattingViewModel.Js(html)})");
    }

    private void HookNativeFiles(Avalonia.Platform.IPlatformHandle? handle)
    {
        if (_nativeFiles is null && OperatingSystem.IsWindows() && handle is Avalonia.Platform.IWindowsWebView2PlatformHandle webView2)
        {
            _nativeFiles = WebView2Files.Attach(webView2.CoreWebView2, (message, paths) => Dispatcher.UIThread.Post(() => OnFileDrop(message, paths)));
        }
    }

    // Ctrl+V with files copied in the file manager: attached like dropped ones. The paths come from the page (file://
    // URIs) or from the system clipboard; without any (a screenshot) the page uses the content itself.
    private async Task OnFilePasteAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
        {
            paths = await ClipboardFiles.PathsAsync(TopLevel.GetTopLevel(this)?.Clipboard);
        }

        if (paths.Count > 0)
        {
            FilesDropped?.Invoke(this, new EditorFileDrop(paths, Link: false, Ask: false, default));
        }
        else
        {
            await ScriptAsync($"neruna.usePastedFiles({MaxDroppedBytes.ToString(System.Globalization.CultureInfo.InvariantCulture)})");
        }
    }

    private void OnFileDrop(string json, IReadOnlyList<string> paths)
    {
        JsonElement message;
        try
        {
            message = JsonDocument.Parse(json).RootElement;
        }
        catch (JsonException)
        {
            return;
        }

        var ask = _secondaryDrag;
        _secondaryDrag = false;
        if (paths.Count == 0)
        {
            // No paths (WebKit without file:// URIs): the content only, to attach.
            ScriptAsync($"neruna.readDroppedFiles({MaxDroppedBytes.ToString(System.Globalization.CultureInfo.InvariantCulture)})").Forget();
            return;
        }

        var link = Bool(message, "ctrl") || DragKeys.IsControlDown();
        var position = new Avalonia.Point(
            message.TryGetProperty("x", out var x) && x.TryGetDouble(out var px) ? px : 0,
            message.TryGetProperty("y", out var y) && y.TryGetDouble(out var py) ? py : 0);
        FilesDropped?.Invoke(this, new EditorFileDrop(paths, link, ask, position));
    }

    /// <summary>Set by the snapshot tool and tests: headless rendering has no native WebView.</summary>
    public static bool ForcePlainText { get; set; }

    /// <summary>
    /// Einstellungen → Schreiben → "Nur Text": the simple text box from the start, the formatting editor (WebView) is
    /// not even loaded.
    /// </summary>
    public static bool PlainTextOnly { get; set; }

    /// <summary>
    /// Snapshot tool only: without a WebView, show the content read-only with the HTML renderer of the reading pane
    /// and report "rich", so screenshots look like the real editor (formatting toolbar, formatted text).
    /// </summary>
    public static bool ScreenshotPreview { get; set; }

    private TheArtOfDev.HtmlRenderer.Avalonia.HtmlPanel? _preview;
    private Border? _previewBorder;

    public bool IsRich => _ready && _fallback is null;

    public bool IsPlainText => _fallback is not null;

    public void Load(string html, string font, double sizePt, string placeholder)
    {
        _content = (html, font, sizePt, placeholder);
        if (_preview is not null)
        {
            ShowPreview();
        }
        else if (_fallback is not null)
        {
            _loadedText = PlainTextOf(html);
            _fallback.Text = _loadedText;
        }
        else if (_ready)
        {
            PushContentAsync().Forget();
        }
    }

    // Screenshot preview: shown like the reading pane (dark page in the dark theme). A fresh panel each time: the
    // renderer ignores a changed base stylesheet once it has shown text.
    private void ShowPreview()
    {
        var (html, dark) = Infrastructure.MailPaper.Prepare(ShowChecklists(PreviewHtml()), Infrastructure.MailPaper.IsDarkTheme);
        var paper = dark ? Infrastructure.MailPaper.DarkBrush : Avalonia.Media.Brushes.White;
        _preview = new TheArtOfDev.HtmlRenderer.Avalonia.HtmlPanel
        {
            Background = paper,
            BaseStylesheet = dark ? Infrastructure.MailPaper.DarkStylesheet : Infrastructure.MailPaper.LightStylesheet,
        };
        _previewBorder!.Background = paper;
        _previewBorder.Child = _preview;
        _preview.Text = html;
    }

    // The preview has no CSS boxes: ticked and open items get a box character (only shown, never saved).
    private static string ShowChecklists(string html) =>
        System.Text.RegularExpressions.Regex.Replace(
            html.Replace("class=\"neruna-checklist\"", "class=\"neruna-checklist\" style=\"list-style: none; padding-left: 0.3em\"", StringComparison.Ordinal),
            "(<li\\b[^>]*data-checked=\"(true|false)\"[^>]*>)", m => (m.Groups[1].Value.Contains("style=\"", StringComparison.Ordinal)
                ? m.Groups[1].Value.Replace("style=\"", "style=\"list-style-type: none; ", StringComparison.Ordinal)
                : m.Groups[1].Value.Replace("<li", "<li style=\"list-style-type: none\"", StringComparison.Ordinal)) + (m.Groups[2].Value == "true" ? "☑ " : "☐ "));

    private string PreviewHtml() => _content is { } c
        ? $"<div style=\"font-family:{c.Font};font-size:{c.Size.ToString(System.Globalization.CultureInfo.InvariantCulture)}pt\">{c.Html}</div>"
        : string.Empty;

    public async Task<string?> GetHtmlAsync()
    {
        if (_preview is not null)
        {
            return PreviewHtml();
        }

        if (!IsRich || _web is null)
        {
            return null;
        }

        try
        {
            return _lastHtml = Unwrap(await ScriptAsync("neruna.getHtml()"));
        }
        catch (InvalidOperationException)
        {
            // The web view lost its page (unloaded while the draft is captured, e.g. "in eigenem Fenster"): the last
            // state read; null lets the caller take the prepared content.
            return _lastHtml;
        }
    }

    private string? _lastHtml;

    public string? LastHtml => _preview is not null ? PreviewHtml() : _lastHtml;

    public async Task<string?> GetBodyHtmlAsync()
    {
        if (!IsRich || _web is null)
        {
            return null;
        }

        return Unwrap(await ScriptAsync("neruna.getBodyHtml()"));
    }

    public string GetPlainText() => _fallback?.Text ?? string.Empty;

    private IReadOnlyDictionary<string, (string Html, string Text)> _shortcuts = new Dictionary<string, (string Html, string Text)>();

    public void SetShortcuts(IReadOnlyDictionary<string, (string Html, string Text)> shortcuts)
    {
        _shortcuts = shortcuts;
        PushShortcutsAsync().Forget();
    }

    private async Task PushShortcutsAsync()
    {
        if (_web is not null && _ready)
        {
            var map = System.Text.Json.JsonSerializer.Serialize(_shortcuts.ToDictionary(p => p.Key, p => p.Value.Html));
            await ScriptAsync($"neruna.setShortcuts({map})");
        }
    }

    // Plain-text mode: "key::" right before the caret becomes the template's text.
    private bool _autoLists = true;

    public void SetAutoLists(bool enabled)
    {
        _autoLists = enabled;
        if (_web is not null && _ready)
        {
            ScriptAsync($"neruna.setAutoLists({(enabled ? "true" : "false")})").Forget();
        }
    }

    private double _paragraphSpacing = Neruna.Core.SettingKeys.DefaultParagraphSpacing;

    public void SetParagraphSpacing(double lines)
    {
        _paragraphSpacing = lines;
        if (_web is not null && _ready)
        {
            PushParagraphSpacingAsync().Forget();
        }
    }

    private Task<string?> PushParagraphSpacingAsync() =>
        ScriptAsync($"neruna.setParagraphSpacing({_paragraphSpacing.ToString(System.Globalization.CultureInfo.InvariantCulture)})");

    // "kürzel::" typed, or "kürzel" and Tab (suffix ""): the template instead. False when there is none (Tab then moves on).
    private bool ExpandPlainShortcut(string suffix = "::")
    {
        if (_fallback is null || _shortcuts.Count == 0)
        {
            return false;
        }

        var text = _fallback.Text ?? string.Empty;
        var caret = Math.Clamp(_fallback.CaretIndex, 0, text.Length);
        var match = System.Text.RegularExpressions.Regex.Match(text[..caret], @"(?:^|[^\p{L}\p{N}_-])([\p{L}\p{N}_-]+)" + System.Text.RegularExpressions.Regex.Escape(suffix) + "$");
        if (!match.Success || !_shortcuts.TryGetValue(match.Groups[1].Value, out var template))
        {
            return false;
        }

        var start = caret - match.Groups[1].Length - suffix.Length;
        _fallback.Text = text[..start] + template.Text + text[caret..];
        _fallback.CaretIndex = start + template.Text.Length;
        return true;
    }

    public async Task InsertAsync(string html, string text)
    {
        if (_fallback is not null)
        {
            var caret = Math.Clamp(_fallback.CaretIndex, 0, (_fallback.Text ?? string.Empty).Length);
            _fallback.Text = (_fallback.Text ?? string.Empty).Insert(caret, text);
            _fallback.CaretIndex = caret + text.Length;
            _fallback.Focus();
            return;
        }

        await RunAsync($"neruna.insertHtml({FormattingViewModel.Js(html)})");
    }

    public async Task<EditorTexts> GetTextsAsync()
    {
        if (_fallback is not null)
        {
            return new EditorTexts(_fallback.Text ?? string.Empty, string.Empty, _fallback.SelectedText ?? string.Empty);
        }

        if (!IsRich || _web is null)
        {
            return new EditorTexts(string.Empty, string.Empty, string.Empty);
        }

        var json = Unwrap(await ScriptAsync("neruna.texts()"));
        return json is null ? new EditorTexts(string.Empty, string.Empty, string.Empty)
            : JsonSerializer.Deserialize<EditorTexts>(json, WebJson) ?? new EditorTexts(string.Empty, string.Empty, string.Empty);
    }

    public async Task<bool> ReplaceTextAsync(string html, string text, bool selectionOnly)
    {
        if (_fallback is not null)
        {
            // The plain-text box: the marked part, or the whole text.
            var current = _fallback.Text ?? string.Empty;
            if (selectionOnly)
            {
                var start = Math.Min(_fallback.SelectionStart, _fallback.SelectionEnd);
                var length = Math.Abs(_fallback.SelectionEnd - _fallback.SelectionStart);
                if (length == 0)
                {
                    return false;
                }

                _fallback.Text = current[..start] + text + current[(start + length)..];
            }
            else
            {
                _fallback.Text = text;
            }

            return true;
        }

        return IsRich && _web is not null
               && Unwrap(await ScriptAsync($"neruna.replaceText({FormattingViewModel.Js(html)}, {(selectionOnly ? "true" : "false")})")) == "ok";
    }

    public async Task UndoAsync(bool redo)
    {
        if (_fallback is { } box)
        {
            if (redo)
            {
                box.Redo();
            }
            else
            {
                box.Undo();
            }

            return;
        }

        await RunAsync($"neruna.exec({FormattingViewModel.Js(redo ? "redo" : "undo")})");
    }

    public async Task RunAsync(string script)
    {
        if (IsRich && _web is not null)
        {
            await ScriptAsync(script);
        }
    }

    private void ReturnKeyboardToWindow()
    {
        var top = TopLevel.GetTopLevel(this);
        if (OperatingSystem.IsWindows() && top?.TryGetPlatformHandle() is { } handle && handle.Handle != IntPtr.Zero)
        {
            _ = NativeFocus.SetFocus(handle.Handle);
        }
        else if (top is Window window)
        {
            window.Activate();
        }
    }

    private static class NativeFocus
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        internal static extern IntPtr SetFocus(IntPtr window);
    }

    public void FocusEditor(int caret = -1)
    {
        if (_fallback is not null)
        {
            _fallback.Focus();
            if (caret >= 0)
            {
                _fallback.CaretIndex = Math.Min(caret, _fallback.Text?.Length ?? 0);
            }
        }
        else
        {
            _web?.Focus();
            _ = RunAsync(caret >= 0 ? $"neruna.focusAt({caret.ToString(System.Globalization.CultureInfo.InvariantCulture)})" : "neruna.focus()");
        }
    }

    public async Task<int> GetCaretAsync()
    {
        if (_fallback is not null)
        {
            return _fallback.CaretIndex;
        }

        if (!IsRich || _web is null)
        {
            return -1;
        }

        try
        {
            return int.TryParse(Unwrap(await ScriptAsync("neruna.caret()")), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var at) ? at : -1;
        }
        catch (InvalidOperationException)
        {
            return -1;
        }
    }

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_web is null && _fallback is null && _previewBorder is null)
        {
            Start();
        }

        _window = TopLevel.GetTopLevel(this)?.DataContext as ViewModels.MainWindowViewModel;
        if (_window is not null)
        {
            _window.PropertyChanged += OnWindowChanged;
            FollowOverlay();
        }
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_window is not null)
        {
            _window.PropertyChanged -= OnWindowChanged;
            _window = null;
        }
    }

    // The main window this editor is in (compose in the reading pane), for its dialogs.
    private ViewModels.MainWindowViewModel? _window;

    private void OnWindowChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ViewModels.MainWindowViewModel.HasOverlay))
        {
            FollowOverlay();
        }
    }

    // The system draws the WebView above everything of the window, the dimmed dialog included: while a dialog is
    // open (sync status, account setup …) it steps aside, and comes back unchanged afterwards.
    private void FollowOverlay()
    {
        if (_web is not null && _window is not null)
        {
            _web.IsVisible = !_window.HasOverlay;
        }
    }

    private void Start()
    {
        if (ScreenshotPreview)
        {
            // The margin goes on a border: HtmlPanel cuts off text with its own padding (as in the reading pane).
            _previewBorder = new Border { Padding = new Avalonia.Thickness(12, 10) };
            _host.Children.Add(_previewBorder);
            ShowPreview();
            _ready = true;
            ModeChanged?.Invoke(this, true);
            return;
        }

        if (ForcePlainText || PlainTextOnly)
        {
            UseFallback();
            return;
        }

        try
        {
            _web = new NativeWebView();
            _web.EnvironmentRequested += OnEnvironmentRequested;
            _web.AdapterCreated += (_, args) =>
            {
                var handle = args.TryGetPlatformHandle();
                HookNativeFiles(handle);
                if (OperatingSystem.IsLinux() && handle is { HandleDescriptor: "WebKitWebView" } gtk)
                {
                    SpellLanguages.ApplyGtk(gtk.Handle, _spellLanguage);
                }
            };
            _web.WebMessageReceived += OnWebMessage;
            _web.NavigationStarted += OnNavigationStarting;
            _web.NewWindowRequested += (_, args) => args.Handled = true;
            _host.Children.Add(_web);
            FollowOverlay();
            _web.NavigateToString(EditorPage.Value);
            DispatcherTimer.RunOnce(() =>
            {
                if (!_ready)
                {
                    UseFallback();
                }
            }, StartupTimeout);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // No WebView runtime (e.g. Windows without WebView2, Linux without WebKitGTK).
            UseFallback();
        }
    }

    private void OnEnvironmentRequested(object? sender, WebViewEnvironmentRequestedEventArgs e)
    {
        if (e is Avalonia.Platform.WindowsWebView2EnvironmentRequestedEventArgs windows && _spellLanguage is { } language)
        {
            windows.Language = language;
            windows.UserDataFolder = Path.Combine(WebViewDataFolder, "editor-" + language);
        }
    }

    public async Task SetSpellLanguageAsync(string? code)
    {
        if (code == _spellLanguage)
        {
            return;
        }

        _spellLanguage = code;
        if (_web is null)
        {
            // Not started yet (or the plain-text box): the language applies when the web view comes.
            return;
        }

        // The written text goes over into the new web view; the caret and Ctrl+Z history do not.
        if (_ready && await GetBodyHtmlAsync() is { } html && _content is { } content)
        {
            _content = (html, content.Font, content.Size, content.Placeholder);
        }

        _host.Children.Remove(_web);
        _web = null;
        _ready = false;
        _navigated = false;
        _nativeFiles = null;
        Start();
    }

    // Only the editor page itself; never follow links or redirects inside the editor.
    private void OnNavigationStarting(object? sender, WebViewNavigationStartingEventArgs e)
    {
        if (_navigated)
        {
            e.Cancel = true;
        }

        _navigated = true;
    }

    private void OnWebMessage(object? sender, WebMessageReceivedEventArgs e)
    {
        JsonElement message;
        try
        {
            message = JsonDocument.Parse(Unwrap(e.Body) ?? "{}").RootElement;
        }
        catch (JsonException)
        {
            return;
        }

        switch (message.TryGetProperty("type", out var type) ? type.GetString() : null)
        {
            case "dragging":
                if (Bool(message, "restart"))
                {
                    _secondaryDrag = false;
                }

                _secondaryDrag |= DragKeys.IsSecondaryButtonDown();
                break;
            case "filedrop" when _nativeFiles is null:
                // WebView2 sends the paths separately (WebView2Files); elsewhere they come as file:// URIs.
                OnFileDrop(message.GetRawText(), message.TryGetProperty("uris", out var uris) && uris.ValueKind == JsonValueKind.Array
                    ? [.. uris.EnumerateArray().Select(u => Neruna.Core.Mail.FileLinks.ToPath(u.GetString())).OfType<string>()]
                    : []);
                break;
            case "filepaste":
                OnFilePasteAsync(message.TryGetProperty("uris", out var pastedUris) && pastedUris.ValueKind == JsonValueKind.Array
                    ? [.. pastedUris.EnumerateArray().Select(u => Neruna.Core.Mail.FileLinks.ToPath(u.GetString())).OfType<string>()]
                    : []).Forget();
                break;
            case "filedata" when message.TryGetProperty("name", out var fileName) && fileName.GetString() is { } name:
                FileDataDropped?.Invoke(this, new EditorFileData(name, DataOf(message), Bool(message, "tooLarge")));
                break;
            case "ready":
                _ready = true;
                HookNativeFiles(_web?.TryGetPlatformHandle());
                PushContentAsync().Forget();
                PushShortcutsAsync().Forget();
                ScriptAsync($"neruna.setAutoLists({(_autoLists ? "true" : "false")})").Forget();
                PushParagraphSpacingAsync().Forget();
                if (OperatingSystem.IsLinux())
                {
                    // WebKitGTK in the embedded view gets the keys but draws no caret: the page draws one.
                    ScriptAsync("neruna.drawCaret(true)").Forget();
                }

                ModeChanged?.Invoke(this, true);
                break;
            case "send":
                SendRequested?.Invoke(this, EventArgs.Empty);
                break;
            case "save":
                SaveRequested?.Invoke(this, EventArgs.Empty);
                break;
            case "focusBack":
                // The web view is a window of its own that keeps the keyboard: give it back to the app's window first,
                // else the field before shows a caret but gets no keys (until clicked).
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    ReturnKeyboardToWindow();
                    FocusBackRequested?.Invoke(this, EventArgs.Empty);
                });
                break;
            case "changed":
                ContentChanged?.Invoke(this, EventArgs.Empty);
                break;
            case "html" when message.TryGetProperty("html", out var html):
                _lastHtml = html.GetString();
                break;
            case "image" when message.TryGetProperty("data", out var data) && data.GetString() is { } dataUrl:
                ImagePasted?.Invoke(this, dataUrl);
                break;
            case "state":
                StateChanged?.Invoke(this, new EditorState(
                    Bool(message, "bold"),
                    Bool(message, "italic"),
                    Bool(message, "underline"),
                    Bool(message, "strikethrough"),
                    Bool(message, "bulletList"),
                    Bool(message, "numberedList"),
                    message.TryGetProperty("font", out var font) ? font.GetString() ?? string.Empty : string.Empty,
                    message.TryGetProperty("size", out var size) && size.TryGetDouble(out var pt) ? pt : 0,
                    message.TryGetProperty("color", out var color) ? color.GetString() ?? "#000000" : "#000000",
                    Bool(message, "checklist"),
                    !message.TryGetProperty("canUndo", out var undo) || undo.ValueKind != JsonValueKind.False,
                    !message.TryGetProperty("canRedo", out var redo) || redo.ValueKind != JsonValueKind.False,
                    message.TryGetProperty("highlight", out var highlight) ? highlight.GetString() ?? string.Empty : string.Empty,
                    Bool(message, "quote")));
                break;
        }
    }

    // "data:…;base64,…" from the page's FileReader.
    private static byte[]? DataOf(JsonElement message)
    {
        if (!message.TryGetProperty("data", out var data) || data.GetString() is not { } url || url.IndexOf(',', StringComparison.Ordinal) is var comma && comma < 0)
        {
            return null;
        }

        try
        {
            return Convert.FromBase64String(url[(comma + 1)..]);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private async Task PushContentAsync()
    {
        if (_web is null || _content is not { } content)
        {
            return;
        }

        var script = $"neruna.setContent({Js(content.Html)}, {Js(content.Font)}, {content.Size.ToString(System.Globalization.CultureInfo.InvariantCulture)}, {Js(content.Placeholder)})";
        await ScriptAsync(script);
        await ApplyThemeAsync();
    }

    // The editor page follows the app theme (dark: shown inverted, the mail itself stays as written).
    private async Task ApplyThemeAsync()
    {
        if (_web is not null && _ready)
        {
            await ScriptAsync($"neruna.setDark({(Infrastructure.MailPaper.IsDarkTheme ? "true" : "false")})");
        }
    }

    private static string Normalize(string? text) => (text ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal);

    private void UseFallback()
    {
        if (_fallback is not null)
        {
            return;
        }

        _host.Children.Clear();
        _web = null;
        _loadedText = _content is { } c ? PlainTextOf(c.Html) : string.Empty;
        _fallback = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            VerticalContentAlignment = VerticalAlignment.Top,
            Text = _loadedText,
        };
        // "kürzel" + Tab: the template; otherwise Tab moves on as usual.
        _fallback.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Tab && e.KeyModifiers == Avalonia.Input.KeyModifiers.None && ExpandPlainShortcut(string.Empty))
            {
                e.Handled = true;
            }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        _fallback.TextChanged += (_, _) =>
        {
            ExpandPlainShortcut();
            if (Normalize(_fallback.Text) != Normalize(_loadedText))
            {
                ContentChanged?.Invoke(this, EventArgs.Empty);
            }
        };
        _host.Children.Add(_fallback);
        ModeChanged?.Invoke(this, false);
    }

    // Script results/messages may arrive JSON-encoded (WebView2) or raw, depending on the platform.
    // WebKitGTK (Linux) fails a script whose result is undefined ("Unsupported result type", e.g. neruna.font(…)):
    // every call into the page ends in a string ("" for nothing).
    private Task<string?> ScriptAsync(string expression) => _web is null
        ? Task.FromResult<string?>(null)
        : _web.InvokeScript($"(function () {{ var r = ({expression}); return r == null ? \"\" : String(r); }})()");

    private static string? Unwrap(string? value)
    {
        if (value is { Length: >= 2 } && value[0] == '"' && value[^1] == '"')
        {
            try
            {
                return JsonSerializer.Deserialize<string>(value);
            }
            catch (JsonException)
            {
                return value;
            }
        }

        return value;
    }

    // Keeps the empty lines above a signature, which plain-text conversion would trim.
    private static string PlainTextOf(string html)
    {
        var leading = 0;
        while (html.AsSpan(leading * EmptyLine.Length).StartsWith(EmptyLine, StringComparison.Ordinal))
        {
            leading++;
        }

        return new string('\n', leading) + HtmlText.ToPlainText(html);
    }

    private const string EmptyLine = "<div><br></div>";

    private static string Js(string value) => JsonSerializer.Serialize(value);

    private static bool Bool(JsonElement message, string name) =>
        message.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
}
