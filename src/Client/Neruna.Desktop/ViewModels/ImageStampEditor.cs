using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Neruna.Core.Mail;
using Neruna.Desktop.Infrastructure;
using static Neruna.Core.Localization.Texts;

namespace Neruna.Desktop.ViewModels;

/// <summary>Making a stamp of a picture (a scanned signature): the paper away, cut to what is on it, its name and width.</summary>
internal sealed partial class ImageStampEditor : ObservableObject
{
    private readonly Func<PdfStamp?, Task> _close;
    private StampPicture _source;
    private StampPicture? _result;
    private int _version;

    /// <param name="close">With the stamp, or null when cancelled.</param>
    public ImageStampEditor(StampPicture source, string name, Func<PdfStamp?, Task> close)
    {
        _source = source;
        _close = close;
        Name = name;
        RemovesPaper = !StampImage.IsTransparent(source);
        Updated = UpdateAsync();
    }

    [ObservableProperty]
    public partial string Name { get; set; }

    /// <summary>In the PDF, in millimetres.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WidthText))]
    public partial double Width { get; set; } = 50;

    public string WidthText => F("{0} mm", Math.Round(Width));

    /// <summary>"Hintergrund transparent machen" – off for a picture that already is, or a logo with a background.</summary>
    [ObservableProperty]
    public partial bool RemovesPaper { get; set; }

    /// <summary>How much counts as paper, 0 – 1.</summary>
    [ObservableProperty]
    public partial double Strength { get; set; } = 0.3;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial Bitmap? Preview { get; set; }

    /// <summary>The picture as chosen now is worked out (tests wait for it).</summary>
    internal Task Updated { get; private set; }

    partial void OnRemovesPaperChanged(bool value) => Updated = UpdateAsync();

    partial void OnStrengthChanged(double value) => Updated = UpdateAsync();

    private async Task UpdateAsync()
    {
        var version = ++_version;
        var (source, removes, strength) = (_source, RemovesPaper, Strength);
        var result = await Task.Run(() => version != _version ? null : StampImage.Crop(removes ? StampImage.RemovePaper(source, strength) : source));
        if (version == _version && result is not null)
        {
            _result = result;
            Preview = StampImages.ToBitmap(result);
        }
    }

    [RelayCommand]
    private void Turn()
    {
        _source = StampImage.Turn(_source);
        Updated = UpdateAsync();
    }

    private bool CanSave() => Preview is not null;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        await Updated;
        if (_result is { } result)
        {
            var stored = await Task.Run(() => StampImages.ToStored(result));
            await _close(new PdfStamp(Guid.NewGuid(), string.IsNullOrWhiteSpace(Name) ? T("Unterschrift") : Name.Trim(), "#000000", WithName: false, WithDate: false, Image: stored, Width: Math.Round(Width)));
        }
    }

    [RelayCommand]
    private Task CancelAsync() => _close(null);
}
