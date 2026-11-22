using NetVips;
using Yape.Host.Culling;
using Yape.Host.Develop;
using Yape.Host.Library;

namespace Yape.Host.Tests;

public sealed class StitchTests : IDisposable
{
    readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    /// <summary>
    /// A wide scene with texture everywhere (blurred color noise — features to match), cut into frames that overlap
    /// by ~40 %, as a camera panning across it would see it.
    /// </summary>
    List<PhotoFile> Frames(int count, int frame = 700, int step = 400, int height = 500)
    {
        var width = frame + step * (count - 1);
        using var noise = Image.Gaussnoise(width, height, sigma: 60, mean: 128);
        using var rgb = noise.Bandjoin(noise.Rot180().Flip(Enums.Direction.Horizontal).Gaussblur(1), noise.Gaussblur(2))
            .Gaussblur(1.5).Cast(Enums.BandFormat.Uchar).Copy(interpretation: Enums.Interpretation.Srgb);
        var files = new List<PhotoFile>();
        for (var i = 0; i < count; i++)
        {
            var path = _dir.File($"photos/P{i + 1}.jpg");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var cut = rgb.ExtractArea(i * step, 0, frame, height);
            cut.Jpegsave(path, q: 92);
            files.Add(new PhotoFile(path, $"fp{i}", Recipe.Neutral, frame, height));
        }
        return files;
    }

    [Fact]
    public void Overlapping_frames_become_one_wide_photo_next_to_them()
    {
        var files = Frames(3);
        var folder = Path.Combine(Path.GetDirectoryName(files[0].Path)!, Stitching.DerivedFolder);

        var result = Stitching.Stitch(files, "scans", folder);

        Assert.True(File.Exists(result.Path));
        Assert.Equal(folder, Path.GetDirectoryName(result.Path));
        Assert.Equal("P1-P3 panorama.jpg", Path.GetFileName(result.Path));
        // The scene was 1500 × 500; the stitch gets close (registration isn't pixel-exact).
        Assert.InRange(result.Width, 1350, 1650);
        Assert.InRange(result.Height, 450, 560);
        using var img = Image.NewFromFile(result.Path);
        Assert.Equal((result.Width, result.Height), (img.Width, img.Height));
        // The originals are untouched, and a second stitch doesn't overwrite the first.
        Assert.Equal(3, Directory.GetFiles(Path.GetDirectoryName(files[0].Path)!, "*.jpg").Length);
        Assert.Equal("P1-P3 panorama 2.jpg", Path.GetFileName(Stitching.Stitch(files, "scans", folder).Path));
    }

    [Fact]
    public void Photos_that_dont_overlap_are_refused_with_a_reason()
    {
        var a = Frames(1)[0];
        using var other = Image.Black(700, 500, bands: 3).NewFromImage(200, 30, 30).Cast(Enums.BandFormat.Uchar);
        var flat = _dir.File("photos/flat.jpg");
        other.Jpegsave(flat);
        var e = Assert.ThrowsAny<Exception>(() =>
            Stitching.Stitch([a, new PhotoFile(flat, "fpx", Recipe.Neutral)], "panorama", _dir.File("out")));
        Assert.Contains("overlap", e.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_crop_cuts_the_black_surround_but_not_black_inside_the_photo()
    {
        // 400 × 200: black all round except a gray rectangle 50..350 × 40..160, which has a black hole inside.
        var (w, h) = (400, 200);
        var rgb = new byte[w * h * 3];
        for (var y = 40; y < 160; y++)
            for (var x = 50; x < 350; x++)
            {
                var hole = x is > 150 and < 170 && y is > 90 and < 110;
                for (var c = 0; c < 3; c++) rgb[(y * w + x) * 3 + c] = (byte)(hole ? 0 : 128);
            }

        var crop = Stitching.InnerCrop(rgb, w, h)!;

        Assert.InRange(crop.X * w, 50, 53);
        Assert.InRange(crop.Y * h, 40, 43);
        Assert.InRange((crop.X + crop.W) * w, 347, 350);
        Assert.InRange((crop.Y + crop.H) * h, 157, 160);
        Assert.Null(Stitching.InnerCrop(Enumerable.Repeat((byte)90, w * h * 3).ToArray(), w, h)); // nothing to cut
    }

    [Fact]
    public void Every_frame_gets_the_same_color_edit_and_nothing_per_frame()
    {
        var shared = Stitching.SharedEdit(new Recipe
        {
            Exposure = 0.5, Temp = 10, Look = "teal-orange", Rotate = 1, Crop = new CropRect(0.1, 0.1, 0.5, 0.5), Vignette = -40,
            Grain = 20, Blur = 30, Sharpening = 40, Masks = [new Mask { Kind = Mask.Sky, Exposure = -1 }],
        });
        Assert.Equal(new Recipe { Exposure = 0.5, Temp = 10, Look = "teal-orange" }.Clamped(), shared);
    }

    [Fact]
    public void The_crop_rides_to_the_new_photo_in_its_sidecar()
    {
        var files = Frames(3);
        var result = Stitching.Stitch(files, "scans", _dir.File("photos/" + Stitching.DerivedFolder));
        if (result.Crop is null) return; // a perfectly rectangular stitch needs none
        var marks = Sidecars.Read(Sidecars.PathFor(result.Path))!;
        Assert.Equal(result.Crop, Recipe.FromJson(marks.Recipe)!.Crop);
    }

    [Fact]
    public void A_frame_that_doesnt_fit_is_left_out_and_named()
    {
        var files = Frames(3);
        using var stranger = Image.Gaussnoise(700, 500, sigma: 30, mean: 100).Gaussblur(8).Bandjoin(Image.Black(700, 500), Image.Black(700, 500))
            .Cast(Enums.BandFormat.Uchar).Copy(interpretation: Enums.Interpretation.Srgb);
        var odd = _dir.File("photos/ODD.jpg");
        stranger.Jpegsave(odd);
        files.Add(new PhotoFile(odd, "odd", Recipe.Neutral, 700, 500));

        var result = Stitching.Stitch(files, "scans", _dir.File("photos/" + Stitching.DerivedFolder));

        Assert.InRange(result.Width, 1350, 1650); // the three that fit
        Assert.Equal("Used 3 of 4 photos: ODD.jpg didn't overlap enough with the rest.", result.Note);
    }
}
