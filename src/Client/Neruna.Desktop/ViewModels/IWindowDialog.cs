using CommunityToolkit.Mvvm.Input;

namespace Neruna.Desktop.ViewModels;

/// <summary>A dialog that opens in a window of its own and does not block the others (see <see cref="MainWindowViewModel.OpenDialog"/>).</summary>
internal interface IWindowDialog
{
    string WindowTitle { get; }

    /// <summary>Closing the window (its X) is the same as "Abbrechen".</summary>
    IRelayCommand CancelCommand { get; }
}
