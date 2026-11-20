using NetVips;
using Yape.Host.Library;

namespace Yape.Host.Tests;

public class ThumbnailTests
{
    [Fact]
    public void Applies_EXIF_orientation()
    {
        using var dir = new TempDir();
        // Stored landscape, tagged "rotate 90° CW": shown portrait.
        var path = Fixtures.Jpeg(dir.File("rotated.jpg"), 600, 400, orientation: 6);

        using var thumb = Image.NewFromBuffer(Thumbnails.Render(path, 480));

        Assert.Equal(320, thumb.Width);
        Assert.Equal(480, thumb.Height);
    }

    [Fact]
    public void Never_enlarges()
    {
        using var dir = new TempDir();
        var path = Fixtures.Jpeg(dir.File("small.jpg"), 300, 200);

        using var thumb = Image.NewFromBuffer(Thumbnails.Render(path, 480));

        Assert.Equal(300, thumb.Width);
    }

    [Fact]
    public void Turns_a_16_bit_TIFF_into_an_8_bit_sRGB_JPEG()
    {
        using var dir = new TempDir();
        var path = Fixtures.Tiff16(dir.File("handoff.tif"));

        using var thumb = Image.NewFromBuffer(Thumbnails.Render(path, 480));

        Assert.Equal(Enums.BandFormat.Uchar, thumb.Format);
        Assert.Equal(3, thumb.Bands);
        Assert.Equal(480, thumb.Width);
        // The gradient survives the 16 → 8 bit conversion (not clipped to white or black).
        var corner = thumb.Getpoint(thumb.Width - 1, thumb.Height - 1);
        Assert.InRange(corner[0], 200, 255);
        Assert.InRange(corner[2], 100, 140);
    }

    [Fact]
    public void Converts_a_Display_P3_photo_to_sRGB()
    {
        using var dir = new TempDir();
        // A saturated red stored as P3 numbers: shown without conversion it would come out a different red.
        var path = Fixtures.P3Jpeg(dir.File("p3.jpg"), 220, 40, 40);

        using var thumb = Image.NewFromBuffer(Thumbnails.Render(path, 480));

        var px = thumb.Getpoint(32, 32);
        Assert.InRange(px[0], 214, 226);
        Assert.InRange(px[1], 32, 48);
        Assert.InRange(px[2], 32, 48);
    }
}
