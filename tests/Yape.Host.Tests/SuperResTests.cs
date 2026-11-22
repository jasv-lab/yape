using NetVips;
using Yape.Host.Develop;
using Yape.Host.Library;

namespace Yape.Host.Tests;

public sealed class SuperResTests(Xunit.Abstractions.ITestOutputHelper output) : IDisposable
{
    readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    const int TW = 1200, TH = 800; // the truth; frames are half that

    /// <summary>Fine detail near what half resolution can still hold: small blocks and lines over soft texture.</summary>
    static Image Truth()
    {
        var rnd = new Random(5);
        using var noise = Image.Gaussnoise(TW + 16, TH + 16, sigma: 35, mean: 128).Gaussblur(1.5);
        var img = noise.Bandjoin(noise.Flip(Enums.Direction.Horizontal), noise.Rot180()).Cast(Enums.BandFormat.Uchar);
        return img.Mutate(m =>
        {
            for (var k = 0; k < 1500; k++)
            {
                double[] c = [rnd.Next(0, 255), rnd.Next(0, 255), rnd.Next(0, 255)];
                m.DrawRect(c, rnd.Next(0, TW + 10), rnd.Next(0, TH + 10), rnd.Next(2, 9), rnd.Next(2, 9), fill: true);
            }
            for (var k = 0; k < 200; k++)
                m.DrawLine([255.0, 255, 255], rnd.Next(0, TW), rnd.Next(0, TH), rnd.Next(0, TW), rnd.Next(0, TH));
        });
    }

    /// <summary>A handheld frame: the truth shifted by (dx, dy) truth px — half a frame pixel per step — then halved.</summary>
    string Frame(Image truth, int i, int dx, int dy)
    {
        using var cut = truth.ExtractArea(8 + dx, 8 + dy, TW, TH);
        using var half = cut.Shrink(2, 2);
        var path = _dir.File($"burst/S{i + 1:00}.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        half.Jpegsave(path, q: 97);
        return path;
    }

    static double Rmse(Image a, Image b)
    {
        using var d = (a.Cast(Enums.BandFormat.Double) - b.Cast(Enums.BandFormat.Double)).ExtractArea(60, 60, a.Width - 120, a.Height - 120);
        using var sq = d * d;
        return Math.Sqrt(sq.Avg());
    }

    [Fact]
    public void A_burst_upscales_closer_to_the_truth_than_one_frame_can()
    {
        using var truth = Truth();
        (int X, int Y)[] offsets = [(0, 0), (1, 0), (0, 1), (1, 1), (2, 1), (1, 2), (3, 0), (0, 3)];
        var files = offsets.Select((o, i) => new PhotoFile(Frame(truth, i, o.X, o.Y), $"s{i}", Recipe.Neutral)).ToList();

        var result = Stacking.Merge(files, Stacking.SuperRes, _dir.File("burst/yape-derived"));

        Assert.EndsWith("S01-S08 2x.tif", result.Path);
        Assert.Equal((TW, TH), (result.Width, result.Height));
        // The truth as the reference frame (the middle one, offset (2, 1)) sees it.
        var (rx, ry) = offsets[files.Count / 2];
        using var target = truth.ExtractArea(8 + rx, 8 + ry, TW, TH);
        using var sr = Image.NewFromFile(result.Path).Cast(Enums.BandFormat.Double) / 257;
        using var one = Image.NewFromFile(files[files.Count / 2].Path).Resize(2, kernel: Enums.Kernel.Lanczos3);
        var (errBurst, errOne) = (Rmse(sr, target), Rmse(one, target));
        output.WriteLine($"RMSE against the truth: burst {errBurst:0.0}, one frame upscaled {errOne:0.0}");
        Assert.True(errBurst < errOne * 0.85, $"RMSE: burst {errBurst:0.0}, one frame {errOne:0.0}");
    }

    [Fact]
    public void Too_few_frames_are_refused()
    {
        using var truth = Truth();
        var files = Enumerable.Range(0, 3).Select(i => new PhotoFile(Frame(truth, i, i, 0), $"s{i}", Recipe.Neutral)).ToList();
        var e = Assert.Throws<Stacking.StackException>(() => Stacking.Merge(files, Stacking.SuperRes, _dir.File("out")));
        Assert.Contains("four", e.Message);
    }
}
