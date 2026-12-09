using Avalonia.Controls;
using Avalonia.Interactivity;
using Neruna.Desktop.ViewModels;

namespace Neruna.Desktop.Views;

internal sealed partial class EventEditorView : UserControl
{
    public EventEditorView()
    {
        InitializeComponent();
    }

    // Ready to type the title, as in the task editor (not for a read-only event).
    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        if (DataContext is EventEditorViewModel { IsReadOnly: false })
        {
            this.FindControl<TextBox>("TitleBox")?.Focus();
        }
    }

    private async void OnJoinMeeting(object? sender, RoutedEventArgs e)
    {
        if (DataContext is EventEditorViewModel { MeetingUrl: { } url } && Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && TopLevel.GetTopLevel(this) is { } top)
        {
            await top.Launcher.LaunchUriAsync(uri);
        }
    }

    private async void OnCopyMeetingLink(object? sender, RoutedEventArgs e)
    {
        if (DataContext is EventEditorViewModel { MeetingUrl: { } url } && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, url);
        }
    }
}
