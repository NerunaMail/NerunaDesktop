using Neruna.Core.Cloud;
using Neruna.Core.Mail;

namespace Neruna.Client.Tests;

/// <summary>Stamps made of a picture: a scanned signature without the paper, and kept on this device only.</summary>
public class StampImageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A photo: paper from bright to dim, a blue stroke across the middle, one speck of dust.
    private static StampPicture Photo()
    {
        const int Width = 400, Height = 200;
        var pixels = new byte[Width * Height * 4];
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                var light = 1 - (0.45 * x / Width);
                var ink = y is >= 98 and <= 102 && x is >= 100 and <= 300;
                var dust = x == 20 && y == 20;
                var i = ((y * Width) + x) * 4;
                pixels[i] = (byte)((ink ? 160 : dust ? 40 : 235) * light);
                pixels[i + 1] = (byte)((ink ? 50 : dust ? 40 : 240) * light);
                pixels[i + 2] = (byte)((ink ? 30 : dust ? 40 : 245) * light);
                pixels[i + 3] = 255;
            }
        }

        return new StampPicture(pixels, Width, Height);
    }

    [Theory]
    [InlineData(0.1)]
    [InlineData(0.3)]
    [InlineData(1)]
    public void Only_the_ink_stays(double strength)
    {
        var result = StampImage.RemovePaper(Photo(), strength);
        int Alpha(int x, int y) => result.Pixels[(((y * result.Width) + x) * 4) + 3];

        // The paper is gone where it is bright and where it is in the shadow.
        foreach (var (x, y) in new[] { (5, 5), (50, 100), (200, 50), (200, 150), (350, 100), (395, 195) })
        {
            Assert.Equal(0, Alpha(x, y));
        }

        Assert.All(new[] { 110, 200, 290 }, x => Assert.Equal(255, Alpha(x, 100)));

        // … and it is still blue.
        var i = ((100 * result.Width) + 150) * 4;
        Assert.True(result.Pixels[i] > result.Pixels[i + 2] + 60);
    }

    [Fact]
    public void The_empty_border_goes_and_dust_does_not_keep_it()
    {
        var cropped = StampImage.Crop(StampImage.RemovePaper(Photo(), 0.3));
        Assert.InRange(cropped.Width, 201, 215);
        Assert.InRange(cropped.Height, 5, 15);

        // Nothing on it: left as it is.
        var empty = new StampPicture(new byte[10 * 10 * 4], 10, 10);
        Assert.Same(empty, StampImage.Crop(empty));
    }

    [Fact]
    public void Turning_and_transparent_pictures()
    {
        var picture = new StampPicture([1, 1, 1, 255, 2, 2, 2, 255], 2, 1);
        var turned = StampImage.Turn(picture);
        Assert.Equal((1, 2), (turned.Width, turned.Height));
        Assert.Equal([1, 1, 1, 255, 2, 2, 2, 255], turned.Pixels);
        Assert.Equal(picture.Pixels, StampImage.Turn(StampImage.Turn(StampImage.Turn(turned))).Pixels);

        Assert.False(StampImage.IsTransparent(Photo()));
        Assert.True(StampImage.IsTransparent(StampImage.RemovePaper(Photo(), 0.3)));
    }

    [Fact]
    public async Task A_signature_stays_on_this_device()
    {
        await using var env = await TestEnvironment.CreateAsync();
        var settings = env.Get<Neruna.Core.ISettingsStore>();
        var service = new QuickActionService(settings);
        var text = new PdfStamp(Guid.NewGuid(), "Visiert", "#0F6CBD");
        var signature = new PdfStamp(Guid.NewGuid(), "Unterschrift", "#000000", false, false, "R0VIRUlN", 62);
        await service.SaveStampsAsync([text, signature], Ct);

        Assert.Equal([text, signature], await service.GetStampsAsync(Ct));

        // The settings that go into the backup (and to the other devices) do not have it.
        var all = await settings.GetAllAsync(Ct);
        Assert.Contains(all, s => s.Value.Contains("R0VIRUlN", StringComparison.Ordinal));
        Assert.DoesNotContain(all, s => SettingsBackupService.IsPersonalSetting(s.Key) && s.Value.Contains("R0VIRUlN", StringComparison.Ordinal));

        // Nor does an exported or shared action.
        var action = new QuickAction(Guid.NewGuid(), "Unterschreiben", "#107C10", new QuickActionCondition { Attachment = QuickActionAttachmentKind.Pdf },
            [new QuickActionStep(QuickActionStepKind.StampPdf) { StampId = signature.Id }, new QuickActionStep(QuickActionStepKind.StampPdf) { StampId = text.Id }]);
        var file = QuickActionService.Export([action], await service.GetStampsAsync(Ct), new Dictionary<Guid, string>(), new Dictionary<Guid, string>());
        Assert.DoesNotContain("R0VIRUlN", file, StringComparison.Ordinal);
        Assert.Contains("Visiert", file, StringComparison.Ordinal);

        await service.SaveStampsAsync([text], Ct);
        Assert.Equal([text], await service.GetStampsAsync(Ct));
    }
}
