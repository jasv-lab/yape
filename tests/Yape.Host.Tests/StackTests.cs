using NetVips;
using Yape.Host.Develop;
using Yape.Host.Library;

namespace Yape.Host.Tests;

public sealed class StackTests : IDisposable
{
    readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    const int W = 900, H = 600;

    /// <summary>
    /// A scene with corners to align on (a few hundred colored blocks over soft texture) and light falling off from
    /// right to left: deep shadow on the left, very bright on the right — what one exposure can't hold. Linear 0…~3.
    /// </summary>
    static Image Scene()
    {
        var rnd = new Random(3);
        using var noise = Image.Gaussnoise(W + 80, H + 80, sigma: 40, mean: 128).Gaussblur(4);
        var canvas = noise.Bandjoin(noise.Rot180(), noise.Flip(Enums.Direction.Horizontal)).Cast(Enums.BandFormat.Uchar);
        canvas = canvas.Mutate(m =>
        {
            for (var k = 0; k < 400; k++)
            {
                double[] color = [rnd.Next(20, 235), rnd.Next(20, 235), rnd.Next(20, 235)];
                int x = rnd.Next(0, W + 60), y = rnd.Next(0, H + 60), size = rnd.Next(8, 40);
                if (k % 3 == 0) m.DrawCircle(color, x, y, size / 2, fill: true);
                else m.DrawRect(color, x, y, size, rnd.Next(8, 40), fill: true);
            }
        });
        using var ramp = Image.Xyz(W + 80, H + 80)[0] / (double)(W + 80);
        using (canvas)
            return (canvas / 255.0 * 0.6 + 0.2) * (ramp * ramp * 3 + 0.01);
    }

    /// <summary>Frame i: the scene shifted a few px (a hand), at `ev` stops, noise added, saved as a JPEG.</summary>
    string Frame(Image scene, int i, double ev, double noise = 0, (int X, int Y)? shift = null, Action<Image>? paint = null)
    {
        var (dx, dy) = shift ?? (i * 7 % 23, i * 5 % 17);
        using var cut = scene.ExtractArea(40 + dx - 11, 40 + dy - 8, W, H);
        var img = cut * Math.Pow(2, ev);
        if (noise > 0)
        {
            using var n = Image.Gaussnoise(W, H, sigma: noise, mean: 0);
            img = img + n.Bandjoin(n.Rot180(), n.Flip(Enums.Direction.Horizontal)) / 255.0;
        }
        // To 8 bits with a plain gamma, clipping like a camera does.
        using var encoded = ((img > 0.0).Ifthenelse(img, 0).Pow(1 / 2.2) * 255).Cast(Enums.BandFormat.Uchar)
            .Copy(interpretation: Enums.Interpretation.Srgb);
        var path = _dir.File($"photos/F{i + 1:00}.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        encoded.Jpegsave(path, q: 95);
        return path;
    }

    static PhotoFile File(string path) => new(path, Path.GetFileName(path), Recipe.Neutral);

    static double[] Channel(string path, int band)
    {
        using var img = Image.NewFromFile(path);
        using var b = img[band].Cast(Enums.BandFormat.Double);
        return b.WriteToMemory<double>();
    }

    [Fact]
    public void Brackets_fuse_into_one_photo_that_keeps_the_highlights()
    {
        using var scene = Scene();
        var files = new[] { -2.0, 0, 2 }.Select((ev, i) => File(Frame(scene, i, ev))).ToList();

        var result = Stacking.Merge(files, Stacking.Hdr, _dir.File("photos/yape-derived"));

        Assert.EndsWith("F01-F03 HDR.tif", result.Path);
        using var hdr = Image.NewFromFile(result.Path);
        Assert.Equal(Enums.BandFormat.Ushort, hdr.Format);
        // The middle exposure clips much of its bright side; the fusion keeps detail there.
        using var mid = Image.NewFromFile(files[1].Path).Cast(Enums.BandFormat.Ushort) * 257;
        static double Share(Image img, int x, Func<Image, Image> test)
        {
            using var area = img.ExtractArea(x, 150, 100, 300).Cast(Enums.BandFormat.Double);
            using var hit = test(area).BandOr();
            return hit.Avg() / 255;
        }
        Image Clipped(Image a) => a >= 64000.0;
        var (clipMid, clipHdr) = (Share(mid, W - 140, Clipped), Share(hdr, W - 140, Clipped));
        Assert.True(clipMid > 0.3 && clipHdr < clipMid / 3, $"clipped: middle frame {clipMid:P0}, HDR {clipHdr:P0}");
        // Mertens keeps the middle exposure's overall tonality (it takes detail, not brightness, from the others —
        // the same as OpenCV's own run on these files): the shadows aren't darker, and lifting them is an edit away.
        double Mean(Image img) => img.ExtractArea(20, 150, 100, 300).Avg();
        Assert.True(Mean(hdr) >= Mean(mid) * 0.97, $"shadows: middle frame {Mean(mid):0}, HDR {Mean(hdr):0}");
        Assert.NotNull(result.Crop); // the shifted frames don't cover the corners
    }

    [Fact]
    public void Averaging_a_noisy_burst_cuts_the_noise()
    {
        using var scene = Scene();
        var files = Enumerable.Range(0, 8).Select(i => File(Frame(scene, i, 0, noise: 25))).ToList();

        var result = Stacking.Merge(files, Stacking.Average, _dir.File("photos/yape-derived"));

        using var avg = Image.NewFromFile(result.Path);
        using var one = Image.NewFromFile(files[4].Path); // the reference (middle) frame
        // Noise: what's left after removing the smooth picture (a blurred copy). 8 frames → about √8 less.
        double Noise(Image img) => (img[1].Cast(Enums.BandFormat.Double) - img[1].Cast(Enums.BandFormat.Double).Gaussblur(3))
            .ExtractArea(200, 150, 400, 300).Deviate();
        var before = Noise(one) * 257;
        var after = Noise(avg);
        Assert.True(after < before * 0.6, $"{after} vs {before}");
    }

    [Fact]
    public void The_median_removes_what_moved_through()
    {
        using var scene = Scene();
        // A white "person" in a different place in each of five frames; the tripod stays put.
        var empty = Frame(scene, 9, -1.5, shift: (11, 8));
        var files = Enumerable.Range(0, 5).Select(i =>
        {
            var path = Frame(scene, i, -1.5, shift: (11, 8));
            using var img = Image.NewFromFile(path);
            using var walked = img.Mutate(m => m.DrawRect([255.0, 255, 255], 100 + i * 150, 250, 60, 120, fill: true));
            var moved = _dir.File($"photos/M{i + 1:00}.jpg");
            walked.Jpegsave(moved, q: 95);
            return File(moved);
        }).ToList();

        var result = Stacking.Merge(files, Stacking.Median, _dir.File("photos/yape-derived"));

        Assert.EndsWith("M01-M05 clean.jpg", result.Path);
        using var clean = Image.NewFromFile(result.Path);
        // Where the person stood in each frame, the scene is back: like a frame nobody walked through.
        using var nobody = Image.NewFromFile(empty);
        for (var i = 0; i < 5; i++)
        {
            var area = (X: 110 + i * 150, Y: 260);
            var got = clean.ExtractArea(area.X, area.Y, 40, 100).Avg();
            var want = nobody.ExtractArea(area.X, area.Y, 40, 100).Avg();
            Assert.True(Math.Abs(got - want) < 6, $"block {i}: {got} vs {want}");
        }
        Assert.Null(result.Crop); // nothing moved the camera
    }

    [Fact]
    public void Unrelated_or_too_few_photos_are_refused_in_words()
    {
        using var scene = Scene();
        var a = File(Frame(scene, 0, 0));
        using var flat = Image.Black(W, H, bands: 3).NewFromImage(90, 90, 90).Cast(Enums.BandFormat.Uchar);
        var b = _dir.File("photos/flat.jpg");
        flat.Jpegsave(b);
        var e = Assert.Throws<Stacking.StackException>(() => Stacking.Merge([a, File(b)], Stacking.Average, _dir.File("out")));
        Assert.Contains("lined up", e.Message);
        Assert.Throws<Stacking.StackException>(() => Stacking.Merge([a, a], Stacking.Median, _dir.File("out")));
    }
}
