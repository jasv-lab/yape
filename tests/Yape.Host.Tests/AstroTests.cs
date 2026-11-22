using NetVips;
using Yape.Host.Develop;
using Yape.Host.Library;

namespace Yape.Host.Tests;

public sealed class AstroTests(Xunit.Abstractions.ITestOutputHelper output) : IDisposable
{
    readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    const int W = 800, H = 500, Horizon = 330, Frames = 9;
    const double Background = 3000, Noise = 1500;

    sealed record Star(double X, double Y, double Amp);

    static readonly Star[] Field = MakeField();

    static Star[] MakeField()
    {
        var rnd = new Random(11);
        return Enumerable.Range(0, 260).Select(_ => new Star(rnd.Next(-60, W + 60), rnd.Next(-60, Horizon - 10), rnd.Next(3000, 40000))).ToArray();
    }

    /// <summary>The sky's turn in frame i: around a pole far above the frame, 0.15° a frame.</summary>
    static (double X, double Y) Turn(Star s, int i)
    {
        var a = (i - Frames / 2) * 0.15 * Math.PI / 180;
        double px = W / 2.0, py = -900;
        var (dx, dy) = (s.X - px, s.Y - py);
        return (px + dx * Math.Cos(a) - dy * Math.Sin(a), py + dx * Math.Sin(a) + dy * Math.Cos(a));
    }

    /// <summary>The ground: a dark, textured hill, the same in every frame (a tripod).</summary>
    static double Ground(int x, int y) => y < Horizon ? double.NaN : 5000 + 2500 * Math.Sin(x * 0.21) * Math.Cos(y * 0.17);

    /// <summary>Frame i as a 16-bit TIFF: stars where the sky has turned to, the fixed ground, noise; a satellite in frame 2.</summary>
    string Frame(int i, bool ground)
    {
        var rnd = new Random(100 + i);
        var data = new ushort[W * H * 3];
        var sky = new double[W * H];
        for (var p = 0; p < sky.Length; p++) sky[p] = Background;
        foreach (var s in Field)
        {
            var (sx, sy) = Turn(s, i);
            for (var y = (int)sy - 4; y <= (int)sy + 4; y++)
                for (var x = (int)sx - 4; x <= (int)sx + 4; x++)
                {
                    if (x < 0 || y < 0 || x >= W || y >= H) continue;
                    var d2 = (x + 0.5 - sx) * (x + 0.5 - sx) + (y + 0.5 - sy) * (y + 0.5 - sy);
                    sky[y * W + x] += s.Amp * Math.Exp(-d2 / (2 * 1.2 * 1.2));
                }
        }
        if (i == 2)
            for (var x = 0; x < W; x++)
            {
                var y = 40 + x / 4;
                if (y < Horizon) for (var t = -1; t <= 1; t++) sky[(y + t) * W + x] += 30000;
            }
        for (var y = 0; y < H; y++)
            for (var x = 0; x < W; x++)
            {
                var g = Ground(x, y);
                var v = ground && !double.IsNaN(g) ? g : sky[y * W + x];
                // Gaussian noise (Box–Muller), fresh per frame.
                var n = Math.Sqrt(-2 * Math.Log(1 - rnd.NextDouble())) * Math.Cos(2 * Math.PI * rnd.NextDouble()) * Noise;
                var u = (ushort)Math.Clamp(v + n, 0, 65535);
                for (var c = 0; c < 3; c++) data[(y * W + x) * 3 + c] = u;
            }
        var path = _dir.File($"night/N{i + 1:00}.tif");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var img = Image.NewFromMemory(data, W, H, 3, Enums.BandFormat.Ushort);
        using var typed = img.Copy(interpretation: Enums.Interpretation.Rgb16);
        typed.Tiffsave(path);
        return path;
    }

    List<PhotoFile> Series(bool ground) =>
        Enumerable.Range(0, Frames).Select(i => new PhotoFile(Frame(i, ground), $"n{i}", Recipe.Neutral)).ToList();

    static double[] Green(string path)
    {
        using var img = Image.NewFromFile(path);
        using var g = img[1].Cast(Enums.BandFormat.Double);
        return g.WriteToMemory<double>();
    }

    /// <summary>The bright stars where the reference frame (the middle one) has them, inside the frame and the sky.</summary>
    static IEnumerable<(int X, int Y)> BrightStars() => Field.Where(s => s.Amp > 25000)
        .Select(s => Turn(s, Frames / 2)).Where(p => p.X > 10 && p.X < W - 10 && p.Y > 10 && p.Y < Horizon - 10)
        .Select(p => ((int)p.X, (int)p.Y));

    static double Peak(double[] img, int x, int y)
    {
        var best = 0.0;
        for (var dy = -1; dy <= 1; dy++)
            for (var dx = -1; dx <= 1; dx++) best = Math.Max(best, img[(y + dy) * W + x + dx]);
        return best - Background;
    }

    /// <summary>Spread of the sky away from every star and the satellite: the noise.</summary>
    static double SkyNoise(double[] img)
    {
        var values = new List<double>();
        for (var y = 200; y < 300; y++)
            for (var x = 100; x < 700; x++)
            {
                if (Field.Any(s => { var (sx, sy) = Turn(s, Frames / 2); return Math.Abs(sx - x) < 9 && Math.Abs(sy - y) < 9; })) continue;
                if (Math.Abs(y - (40 + x / 4)) < 6) continue;
                values.Add(img[y * W + x]);
            }
        var mean = values.Average();
        return Math.Sqrt(values.Average(v => (v - mean) * (v - mean)));
    }

    [Fact]
    public void Stars_line_up_noise_drops_and_the_satellite_goes()
    {
        var files = Series(ground: false);
        var result = Astro.Stack(files, Astro.Sky, _dir.File("night/yape-derived"), null);

        Assert.EndsWith("N01-N09 stacked.tif", result.Path);
        var stacked = Green(result.Path);
        var single = Green(files[Frames / 2].Path);
        var (noiseOne, noiseStack) = (SkyNoise(single), SkyNoise(stacked));
        var stars = BrightStars().ToList();
        var (peakOne, peakStack) = (stars.Average(s => Peak(single, s.X, s.Y)), stars.Average(s => Peak(stacked, s.X, s.Y)));
        output.WriteLine($"noise {noiseOne:0} → {noiseStack:0}; star peaks {peakOne:0} → {peakStack:0} ({stars.Count} stars)");

        Assert.True(noiseStack < noiseOne * 0.5, "the noise drops (9 frames: about a third)");
        // Aligned, the stars stay as sharp as in one frame (trailed they'd lose most of their peak).
        Assert.True(peakStack > peakOne * 0.8, "stars stay points");
        // The satellite (in one frame of nine) is clipped away, not averaged in as a faint line.
        var trail = Enumerable.Range(150, 400).Select(x => stacked[(40 + x / 4) * W + x]).Average();
        Assert.True(trail < Background + 3 * noiseStack, $"satellite trail {trail:0} vs sky {Background}");
    }

    [Fact]
    public void With_the_sky_mask_the_ground_stays_sharp()
    {
        var files = Series(ground: true);
        float SkyMask(int x, int y) => y < Horizon - 2 ? 1f : y > Horizon + 2 ? 0f : 0.5f;

        var split = Green(Astro.Stack(files, Astro.SkyAndGround, _dir.File("night/a"), SkyMask).Path);
        var single = Green(files[Frames / 2].Path);

        double GroundError(double[] img)
        {
            double sum = 0;
            var n = 0;
            for (var y = Horizon + 20; y < H - 20; y++)
                for (var x = 60; x < W - 60; x++)
                {
                    var e = img[y * W + x] - Ground(x, y);
                    sum += e * e;
                    n++;
                }
            return Math.Sqrt(sum / n);
        }
        var (errOne, errSplit) = (GroundError(single), GroundError(split));
        output.WriteLine($"ground error against the true ground: one frame {errOne:0}, stacked {errSplit:0}");
        // Stacked as it is (not turned with the stars), the ground is the true ground with a third of the noise.
        Assert.True(errSplit < errOne * 0.5, $"ground {errOne:0} → {errSplit:0}");
        // And the sky above it still lines up on its stars.
        var stars = BrightStars().ToList();
        Assert.True(stars.Average(s => Peak(split, s.X, s.Y)) > stars.Average(s => Peak(single, s.X, s.Y)) * 0.8);
    }

    [Fact]
    public void Sky_only_on_frames_with_ground_says_what_to_do()
    {
        var files = Series(ground: true);
        var e = Assert.Throws<Stacking.StackException>(() => Astro.Stack(files, Astro.Sky, _dir.File("night/b"), null));
        Assert.Contains("sky + ground", e.Message);
    }

    [Fact]
    public void A_ground_without_the_sky_model_or_too_few_frames_is_refused()
    {
        var files = Series(ground: false).Take(2).ToList();
        Assert.Throws<Stacking.StackException>(() => Astro.Stack(files, Astro.Sky, _dir.File("x"), null));
        var three = Series(ground: false).Take(3).ToList();
        var e = Assert.Throws<Stacking.StackException>(() => Astro.Stack(three, Astro.SkyAndGround, _dir.File("x"), null));
        Assert.Contains("sky model", e.Message);
    }
}
