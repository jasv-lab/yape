using Yape.Host.Develop;

namespace Yape.Host.Tests;

public sealed class ToneMapTests
{
    const int W = 600, H = 300;

    /// <summary>Left half in shadow (linear ~0.02), right half bright (~0.5), both with a fine ±15 % texture.</summary>
    static Pixels Scene()
    {
        var data = new ushort[W * H * 3];
        for (var y = 0; y < H; y++)
            for (var x = 0; x < W; x++)
            {
                var level = x < W / 2 ? 0.02 : 0.5;
                var tex = (x / 3 + y / 3) % 2 == 0 ? 1.15 : 0.85;
                var v = (ushort)(ColorLut.Encode(level * tex) * 65535);
                for (var c = 0; c < 3; c++) data[(y * W + x) * 3 + c] = v;
            }
        return new Pixels(data, W, H);
    }

    static (double Mean, double Contrast) Stats(Pixels p, int x0, int x1)
    {
        var values = new List<double>();
        for (var y = 50; y < H - 50; y++)
            for (var x = x0; x < x1; x++)
                values.Add(ColorLut.Decode(p.Data[(y * W + x) * 3 + 1] / 65535.0));
        var mean = values.Average();
        var sd = Math.Sqrt(values.Average(v => (v - mean) * (v - mean)));
        return (mean, sd / mean);
    }

    [Fact]
    public void Shadows_and_highlights_come_together_and_the_texture_stays()
    {
        var before = Scene();
        var after = Scene();
        ToneMap.Apply(after, 1);

        var (darkBefore, darkTexBefore) = Stats(before, 30, 250);
        var (brightBefore, brightTexBefore) = Stats(before, 350, 570);
        var (darkAfter, darkTexAfter) = Stats(after, 30, 250);
        var (brightAfter, brightTexAfter) = Stats(after, 350, 570);

        // Brightness gap, in stops: 4.6 before; full compression takes most of it away.
        var gapBefore = Math.Log2(brightBefore / darkBefore);
        var gapAfter = Math.Log2(brightAfter / darkAfter);
        Assert.True(gapAfter < gapBefore * 0.5, $"gap {gapBefore:0.00} → {gapAfter:0.00} stops");
        Assert.True(darkAfter > darkBefore * 2, "the shadows come up");
        Assert.True(brightAfter < brightBefore, "the highlights come down");
        // The texture (relative contrast) is kept, even a little lifted.
        Assert.True(darkTexAfter > darkTexBefore * 0.9 && brightTexAfter > brightTexBefore * 0.9,
            $"texture dark {darkTexBefore:0.000} → {darkTexAfter:0.000}, bright {brightTexBefore:0.000} → {brightTexAfter:0.000}");
    }

    [Fact]
    public void The_edge_between_light_and_shade_doesnt_halo()
    {
        var after = Scene();
        ToneMap.Apply(after, 1);
        // Right next to the edge, each side is like the rest of its side — no bright rim on the dark side, no dark
        // rim on the bright side.
        var (nearDark, _) = Stats(after, W / 2 - 12, W / 2 - 3);
        var (farDark, _) = Stats(after, 30, 200);
        var (nearBright, _) = Stats(after, W / 2 + 3, W / 2 + 12);
        var (farBright, _) = Stats(after, 400, 570);
        Assert.InRange(nearDark / farDark, 0.85, 1.2);
        Assert.InRange(nearBright / farBright, 0.85, 1.2);
    }

    [Fact]
    public void Zero_leaves_the_photo_alone()
    {
        var p = Scene();
        ToneMap.Apply(p, 0);
        Assert.Equal(Scene().Data, p.Data);
    }
}
