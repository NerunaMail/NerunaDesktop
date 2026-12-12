using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Neruna.Desktop.ViewModels;

namespace Neruna.Desktop.Views;

internal sealed partial class SearchIndexView : UserControl
{
    private SearchIndexViewModel? _vm;

    public SearchIndexView()
    {
        InitializeComponent();
    }

    // From the search's hint ("in den Einstellungen unter Suchindex einschalten"): the data page scrolls down to here.
    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null)
        {
            _vm.RevealRequested -= OnRevealRequested;
        }

        _vm = DataContext as SearchIndexViewModel;
        if (_vm is not null)
        {
            _vm.RevealRequested += OnRevealRequested;
            OnRevealRequested(this, EventArgs.Empty);
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        OnRevealRequested(this, EventArgs.Empty);
    }

    private void OnRevealRequested(object? sender, EventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        if (_vm is { RevealPending: true } vm && IsEffectivelyVisible && this.IsAttachedToVisualTree())
        {
            vm.RevealPending = false;
            Heading.BringIntoView();
        }
    }, DispatcherPriority.Loaded);
}
