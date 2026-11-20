using MetadataExtractor;
using MetadataExtractor.Formats.Exif;
using NetVips;
using Yape.Host.Develop;
using Yape.Host.Library;

namespace Yape.Host.Tests;

public sealed class DevelopTests : IDisposable
{
    readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    static ushort U(double encoded) => (ushort)Math.Round(encoded * 65535);
    static double E(ushort v) => v / 65535.0;
    static double Lin(ushort v) => ColorLut.Decode(E(v));

    static (double R, double G, double B) Through(Recipe r, double er, double eg, double eb)
    {
        ColorLut.Build(r).Lookup(U(er), U(eg), U(eb), out var or, out var og, out var ob);
        return (E(or), E(og), E(ob));
    }

    [Fact]
    public void A_neutral_recipe_leaves_every_color_as_it_was()
    {
        var lut = ColorLut.Build(Recipe.Neutral with { Exposure = 0 });
        var rnd = new Random(1);
        for (var i = 0; i < 2000; i++)
        {
            ushort r = (ushort)rnd.Next(65536), g = (ushort)rnd.Next(65536), b = (ushort)rnd.Next(65536);
            lut.Lookup(r, g, b, out var or, out var og, out var ob);
            Assert.InRange(or - r, -3, 3);
            Assert.InRange(og - g, -3, 3);
            Assert.InRange(ob - b, -3, 3);
        }
    }

    [Fact]
    public void One_stop_of_exposure_doubles_the_light()
    {
        var gray = ColorLut.Encode(0.1);
        var (r, g, b) = Through(new Recipe { Exposure = 1 }, gray, gray, gray);

        Assert.InRange(ColorLut.Decode(r), 0.19, 0.21);
        Assert.InRange(Math.Abs(r - g) + Math.Abs(g - b), 0, 0.002); // gray stays gray
    }

    [Fact]
    public void Warmer_moves_gray_toward_orange_and_keeps_its_brightness()
    {
        var gray = ColorLut.Encode(0.2);
        var (r, g, b) = Through(new Recipe { Temp = 60 }, gray, gray, gray);

        Assert.True(r > g && g > b);
        var y = 0.2126 * ColorLut.Decode(r) + 0.7152 * ColorLut.Decode(g) + 0.0722 * ColorLut.Decode(b);
        Assert.InRange(y, 0.19, 0.21);
    }

    [Fact]
    public void Saturation_minus_100_is_black_and_white()
    {
        var (r, g, b) = Through(new Recipe { Saturation = -100 }, 0.8, 0.3, 0.2);

        Assert.InRange(Math.Abs(r - g) + Math.Abs(g - b), 0, 0.004);
    }

    [Fact]
    public void A_color_pushed_out_of_gamut_keeps_its_hue_instead_of_clipping_per_channel()
    {
        // A saturated sky blue, boosted hard: per-channel clipping would push it toward cyan.
        var (r, g, b) = Through(new Recipe { Saturation = 100, Exposure = 1 }, 0.25, 0.55, 0.95);

        Assert.True(b >= g && g > r, $"{r} {g} {b}");
        Assert.InRange(r, 0, 1);
        Assert.InRange(b, 0, 1);
    }

    [Fact]
    public void Highlight_recovery_brings_back_what_exposure_blew_out()
    {
        var bright = ColorLut.Encode(0.7);
        var blown = Through(new Recipe { Exposure = 1 }, bright, bright, bright).R;
        var recovered = Through(new Recipe { Exposure = 1, Highlights = -100 }, bright, bright, bright).R;

        Assert.True(blown > 0.99);
        Assert.True(recovered < 0.97, $"{recovered}");
    }

    [Fact]
    public void Recipes_round_trip_compactly_clamp_and_hash_stably()
    {
        var r = new Recipe { Exposure = 0.7, Contrast = 20, Grain = 30 };
        var json = r.ToJson();

        Assert.DoesNotContain("tint", json); // untouched sliders aren't written
        Assert.Equal(r, Recipe.FromJson(json));
        Assert.Equal(r.Hash, Recipe.FromJson(json)!.Hash);
        Assert.Equal("", Recipe.Neutral.Hash);
        Assert.Equal(5, Recipe.FromJson("""{"exposure": 42}""")!.Exposure);
        Assert.Null(Recipe.FromJson("not json"));
    }

    static Pixels Gray(int w, int h, double encoded)
    {
        var data = new ushort[w * h * 3];
        Array.Fill(data, U(encoded));
        return new Pixels(data, w, h);
    }

    [Fact]
    public void Vignette_darkens_the_corners_not_the_center()
    {
        var px = Renderer.Apply(Gray(300, 200, 0.6), new Recipe { Vignette = -80 }, 1);

        var center = px.Data[(100 * 300 + 150) * 3];
        var corner = px.Data[0];
        Assert.InRange(center, U(0.59), U(0.61));
        Assert.True(corner < U(0.45));
    }

    [Fact]
    public void Grain_is_the_same_every_time_for_the_same_photo()
    {
        var a = Renderer.Apply(Gray(200, 200, 0.5), new Recipe { Grain = 50 }, 7);
        var b = Renderer.Apply(Gray(200, 200, 0.5), new Recipe { Grain = 50 }, 7);

        Assert.Equal(a.Data, b.Data);
        Assert.Contains(a.Data, v => v != U(0.5));
    }

    [Fact]
    public void A_16_bit_TIFF_keeps_its_16_bits_into_the_renderer()
    {
        var px = Renderer.Load(Fixtures.Tiff16(_dir.File("t.tif"), 1200, 800), 0);

        Assert.Equal((1200, 800), (px.Width, px.Height));
        // A smooth 16-bit gradient: far more distinct levels than 8 bits could hold.
        Assert.True(px.Data.Where((_, i) => i % 3 == 0).Distinct().Count() > 300);
    }

    [Fact]
    public void Export_writes_the_edit_keeps_the_capture_EXIF_and_never_overwrites()
    {
        var src = Fixtures.Jpeg(_dir.File("in/a.jpg"), 900, 600, orientation: 6, takenAt: "2026:08:14 18:22:05");
        var file = new PhotoFile(src, "fp", new Recipe { Exposure = 1 });
        var folder = _dir.File("out");
        System.IO.Directory.CreateDirectory(folder);

        var first = Exporter.ExportOne(file, 1, new ExportRequest([1], LongEdge: 450), folder);
        var second = Exporter.ExportOne(file, 1, new ExportRequest([1], LongEdge: 450), folder);

        Assert.Equal("a.jpg", Path.GetFileName(first));
        Assert.Equal("a-2.jpg", Path.GetFileName(second));
        using var img = Image.NewFromFile(first);
        Assert.Equal((300, 450), (img.Width, img.Height)); // upright portrait, long edge 450
        var exif = ImageMetadataReader.ReadMetadata(first);
        var sub = exif.OfType<ExifSubIfdDirectory>().Single();
        Assert.Equal("2026:08:14 18:22:05", sub.GetString(ExifDirectoryBase.TagDateTimeOriginal));
        Assert.Equal(1, exif.OfType<ExifIfd0Directory>().Single().GetInt32(ExifDirectoryBase.TagOrientation));
        Assert.True(img.Contains("icc-profile-data"));
        // Brighter than the source: the recipe was applied.
        using var orig = Image.Thumbnail(src, 450);
        Assert.True(img.Avg() > orig.Avg() + 20);
    }

    [Fact]
    public void Auto_brightens_a_dark_photo_and_cools_a_warm_one()
    {
        // Dark and orange-tinted.
        var w = 200;
        var h = 200;
        var data = new ushort[w * h * 3];
        var rnd = new Random(3);
        for (var i = 0; i < w * h; i++)
        {
            var v = 0.12 + rnd.NextDouble() * 0.2;
            data[i * 3] = U(v * 1.4);
            data[i * 3 + 1] = U(v);
            data[i * 3 + 2] = U(v * 0.7);
        }

        var r = AutoTone.Suggest(new Pixels(data, w, h));

        Assert.True(r.Exposure > 0.3, $"{r.Exposure}");
        Assert.True(r.Temp < -10, $"{r.Temp}");
    }
}
