using Avalonia.Controls;
using Avalonia.Threading;

namespace Neruna.Desktop.Views;

internal sealed partial class AccountSetupView : UserControl
{
    public AccountSetupView()
    {
        InitializeComponent();

        // A new account starts with the address: ready to type.
        AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (AddressBox.IsEffectivelyVisible)
            {
                AddressBox.Focus();
            }
        }, DispatcherPriority.Input);

        // Another step (the kind chosen, "Zurück"): the button pressed is gone, the focus with it – the step's first
        // field takes it, so typing and Tab go on in the dialog.
        DataContextChanged += (_, _) =>
        {
            if (DataContext is System.ComponentModel.INotifyPropertyChanged vm)
            {
                vm.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == "Step")
                    {
                        Dispatcher.UIThread.Post(FocusFirstField, DispatcherPriority.Loaded);
                    }
                };
            }
        };
    }

    private void FocusFirstField()
    {
        var stops = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(this).OfType<Avalonia.Input.InputElement>()
            .Where(c => c.Focusable && c.IsEffectivelyVisible && c.IsEffectivelyEnabled && Avalonia.Input.KeyboardNavigation.GetIsTabStop(c))
            .ToList();
        // The first field still to fill (address and name are often already there), else the first one.
        var fields = stops.OfType<TextBox>().Where(t => !t.IsReadOnly).ToList();
        (fields.FirstOrDefault(t => string.IsNullOrEmpty(t.Text)) ?? fields.FirstOrDefault() ?? stops.FirstOrDefault())?.Focus(Avalonia.Input.NavigationMethod.Tab);
    }
}
