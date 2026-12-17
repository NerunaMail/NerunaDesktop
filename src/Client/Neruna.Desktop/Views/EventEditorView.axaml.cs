using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Neruna.Desktop.ViewModels;

namespace Neruna.Desktop.Views;

internal sealed partial class EventEditorView : UserControl
{
    private bool _toggledByUser;
    private bool _checking;
    private double _advancedHeight;

    public EventEditorView()
    {
        InitializeComponent();
        Scroller.SizeChanged += (_, _) => OpenAdvancedIfRoom();
    }

    // A window high enough shows the rare fields at once (below that the description fills the space) – unless the
    // user closed them here. A window as high as its content has no room left over and stays small.
    private void OpenAdvancedIfRoom()
    {
        if (_checking)
        {
            return;
        }

        // After the layout pass that got us here.
        _checking = true;
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                var room = Scroller.Bounds.Height - Form.DesiredSize.Height;
                if (_toggledByUser || room <= Math.Max(100, _advancedHeight) || DataContext is not EventEditorViewModel { ShowAdvanced: false } editor
                    || TopLevel.GetTopLevel(this) is null or Window { SizeToContent: SizeToContent.Height, WindowState: WindowState.Normal })
                {
                    return;
                }

                // How high they are is only known once they are laid out; nothing is drawn in between.
                var before = Form.DesiredSize.Height;
                editor.ShowAdvanced = true;
                UpdateLayout();
                if (Form.DesiredSize.Height > Scroller.Bounds.Height + 1)
                {
                    _advancedHeight = Form.DesiredSize.Height - before;
                    editor.ShowAdvanced = false;
                    UpdateLayout();
                }
            }
            finally
            {
                _checking = false;
            }
        }, DispatcherPriority.Loaded);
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
            // Not scrolled to what was opened: the button stays under the pointer, to close it again.
            _toggledByUser = true;
            editor.ShowAdvanced = !editor.ShowAdvanced;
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
