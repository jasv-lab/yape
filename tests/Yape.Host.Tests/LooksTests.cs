using System.Globalization;
using System.Text;
using Yape.Host.Develop;
using Yape.Host.Develop.Looks;

namespace Yape.Host.Tests;

public sealed class LooksTests : IDisposable
{
    readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    static IEnumerable<(double R, double G, double B)> Colors()
    {
        var rnd = new Random(5);
        for (var i = 0; i < 500; i++) yield return (rnd.NextDouble(), rnd.NextDouble(), rnd.NextDouble());
        yield return (0, 0, 0);
        yield return (1, 1, 1);
    }

    [Fact]
    public void Every_built_in_look_stays_in_range()
    {
        foreach (var look in LookCatalog.BuiltIn)
            foreach (var (r0, g0, b0) in Colors())
            {
                double r = r0, g = g0, b = b0;
                look.Apply(ref r, ref g, ref b);
                Assert.True(r is >= 0 and <= 1 && g is >= 0 and <= 1 && b is >= 0 and <= 1, $"{look.Id}: {r} {g} {b}");
            }
    }

    [Fact]
    public void Black_and_white_looks_are_gray()
    {
        foreach (var look in LookCatalog.BuiltIn.Where(l => l.Group == "B&W" && l.Id != "mono-sepia"))
        {
            double r = 0.8, g = 0.3, b = 0.2;
            look.Apply(ref r, ref g, ref b);
            Assert.True(Math.Abs(r - g) + Math.Abs(g - b) < 0.002, $"{look.Id}: {r} {g} {b}");
        }
    }

    [Fact]
    public void A_red_filter_darkens_a_blue_sky_more_than_plain_black_and_white()
    {
        double Gray(string id)
        {
            double r = 0.3, g = 0.5, b = 0.9; // sky blue
            LookCatalog.Get(id)!.Apply(ref r, ref g, ref b);
            return r;
        }

        Assert.True(Gray("mono-red") < Gray("mono-classic") - 0.05);
    }

    [Fact]
    public void Vivid_slide_saturates_and_muted_documentary_desaturates()
    {
        static double Chroma(double r, double g, double b)
        {
            var (_, a, bb) = Oklab.FromLinear(ColorLut.Decode(r), ColorLut.Decode(g), ColorLut.Decode(b));
            return Math.Sqrt(a * a + bb * bb);
        }
        double C(string id)
        {
            double r = 0.7, g = 0.35, b = 0.3;
            LookCatalog.Get(id)!.Apply(ref r, ref g, ref b);
            return Chroma(r, g, b);
        }
        var before = Chroma(0.7, 0.35, 0.3);

        Assert.True(C("slide-vivid") > before * 1.1);
        Assert.True(C("doc-muted") < before * 0.95);
    }

    [Fact]
    public void Look_amount_0_changes_nothing_and_100_is_the_full_look()
    {
        var plain = ColorLut.Build(Recipe.Neutral);
        var none = ColorLut.Build(new Recipe { Look = "slide-vivid", LookAmount = 0 });
        var full = ColorLut.Build(new Recipe { Look = "slide-vivid" });
        ushort r = 40000, g = 20000, b = 15000;

        plain.Lookup(r, g, b, out var pr, out var pg, out var pb);
        none.Lookup(r, g, b, out var nr, out var ng, out var nb);
        full.Lookup(r, g, b, out var fr, out var fg, out var fb);

        Assert.InRange(nr - pr, -3, 3);
        Assert.InRange(ng - pg, -3, 3);
        Assert.InRange(nb - pb, -3, 3);
        Assert.True(Math.Abs(fr - pr) + Math.Abs(fg - pg) + Math.Abs(fb - pb) > 1000);
    }

    [Fact]
    public void Curves_never_turn_back_on_themselves()
    {
        var rnd = new Random(2);
        for (var t = 0; t < 50; t++)
        {
            var xs = Enumerable.Range(0, 5).Select(_ => rnd.NextDouble()).Append(0).Append(1).Distinct().Order().ToArray();
            var ys = xs.Select(_ => rnd.NextDouble()).Order().ToArray(); // increasing points
            var curve = new Curve(xs.Zip(ys).ToArray());
            var prev = -1.0;
            for (var x = 0.0; x <= 1; x += 0.001)
            {
                Assert.True(curve[x] >= prev - 1e-9);
                prev = curve[x];
            }
        }
        Assert.Equal(0.37, Curve.Identity[0.37], 4);
    }

    static string Cube(string path, int n, Func<double, double, double, (double, double, double)> f)
    {
        var sb = new StringBuilder("TITLE \"test\"\n# a comment\n").Append(CultureInfo.InvariantCulture, $"LUT_3D_SIZE {n}\n");
        for (var b = 0; b < n; b++)
            for (var g = 0; g < n; g++)
                for (var r = 0; r < n; r++)
                {
                    var (x, y, z) = f(r / (n - 1.0), g / (n - 1.0), b / (n - 1.0));
                    sb.Append(CultureInfo.InvariantCulture, $"{x:0.######} {y:0.######} {z:0.######}\n");
                }
        File.WriteAllText(path, sb.ToString());
        return path;
    }

    [Fact]
    public void A_cube_file_is_read_red_fastest_and_interpolated()
    {
        var swap = CubeLook.Load(Cube(_dir.File("swap.cube"), 5, (r, g, b) => (b, g, r)));
        double r = 0.9, g = 0.5, b = 0.1;

        swap.Apply(ref r, ref g, ref b);

        Assert.Equal(0.1, r, 3);
        Assert.Equal(0.5, g, 3);
        Assert.Equal(0.9, b, 3);
        Assert.Throws<FormatException>(() => CubeLook.Load(_dir.File("readme.txt").Also(p => File.WriteAllText(p, "hello"))));
    }

    [Fact]
    public void A_cube_dropped_into_the_looks_folder_becomes_a_look_and_renders()
    {
        var old = LookCatalog.Folder;
        LookCatalog.Folder = Directory.CreateDirectory(_dir.File("looks")).FullName;
        try
        {
            Cube(Path.Combine(LookCatalog.Folder, "Invert.cube"), 3, (r, g, b) => (1 - r, 1 - g, 1 - b));

            Assert.Contains(LookCatalog.All(), l => l.Id == "cube:Invert.cube" && l.Group == "Imported");
            ColorLut.Build(new Recipe { Look = "cube:Invert.cube" }).Lookup(60000, 60000, 60000, out var r, out _, out _);
            Assert.True(r < 8000, $"{r}");
        }
        finally
        {
            LookCatalog.Folder = old;
        }
    }

    [Fact]
    public void A_recipe_with_a_look_hashes_apart_and_full_strength_is_stored_short()
    {
        var r = new Recipe { Look = "neg-natural", LookAmount = 100 }.Clamped();

        Assert.Null(r.LookAmount);
        Assert.Equal("""{"version":1,"look":"neg-natural"}""", r.ToJson());
        Assert.NotEqual(Recipe.Neutral.Hash, r.Hash);
        Assert.False(r.IsNeutral);
        Assert.Null(new Recipe { Look = "  ", LookAmount = 50 }.Clamped().LookAmount);
    }
}

static class TestExtensions
{
    public static T Also<T>(this T value, Action<T> act)
    {
        act(value);
        return value;
    }
}
