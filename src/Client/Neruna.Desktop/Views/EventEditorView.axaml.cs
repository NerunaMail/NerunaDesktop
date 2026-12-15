using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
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

    // The field in place of the button, ready to type in.
    private void OnInvite(object? sender, RoutedEventArgs e)
    {
        if (DataContext is EventEditorViewModel editor)
        {
            editor.ShowAttendees = true;
            Dispatcher.UIThread.Post(() =>
            {
                AttendeesBox.GetVisualDescendants().OfType<TextBox>().FirstOrDefault()?.Focus();
                AttendeesBox.BringIntoView();
            }, DispatcherPriority.Loaded);
        }
    }

    // One service set up: created at once; several: which one.
    private void OnCreateMeeting(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not EventEditorViewModel editor || sender is not Button button)
        {
            return;
        }

        if (editor.MeetingChoices.Count == 1)
        {
            editor.CreateMeetingCommand.Execute(editor.MeetingChoices[0]);
            return;
        }

        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        foreach (var choice in editor.MeetingChoices)
        {
            menu.Items.Add(new MenuItem { Header = choice.Name.Replace("_", "__", StringComparison.Ordinal), Command = editor.CreateMeetingCommand, CommandParameter = choice });
        }

        menu.ShowAt(button);
    }

    private void OnToggleAdvanced(object? sender, RoutedEventArgs e)
    {
        if (DataContext is EventEditorViewModel editor)
        {
            editor.ShowAdvanced = !editor.ShowAdvanced;
            if (editor.ShowAdvanced)
            {
                // Where the window cannot grow any further: scrolled to what was opened.
                Dispatcher.UIThread.Post(() => Advanced.BringIntoView(), DispatcherPriority.Loaded);
            }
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
