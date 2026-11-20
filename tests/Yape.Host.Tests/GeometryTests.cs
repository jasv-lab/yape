using NetVips;
using Yape.Host.Develop;
using Yape.Host.Library;

namespace Yape.Host.Tests;

public sealed class GeometryTests : IDisposable
{
    readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    /// <summary>A dark w×h frame with a bright 20×20 block at (x, y).</summary>
    static Pixels Marked(int w, int h, int x, int y)
    {
        var data = new ushort[w * h * 3];
        Array.Fill(data, (ushort)8000);
        for (var yy = y; yy < y + 20; yy++)
            for (var xx = x; xx < x + 20; xx++)
                for (var c = 0; c < 3; c++)
                    data[(yy * w + xx) * 3 + c] = 60000;
        return new Pixels(data, w, h);
    }

    /// <summary>Center of the bright pixels.</summary>
    static (double X, double Y) Bright(Pixels px)
    {
        double sx = 0, sy = 0;
        var n = 0;
        for (var y = 0; y < px.Height; y++)
            for (var x = 0; x < px.Width; x++)
                if (px.Data[(y * px.Width + x) * 3] > 40000)
                {
                    sx += x;
                    sy += y;
                    n++;
                }
        return n == 0 ? (-1, -1) : (sx / n, sy / n);
    }

    [Fact]
    public void A_quarter_turn_is_clockwise()
    {
        var px = Renderer.Geometry(Marked(300, 200, 0, 0), new Recipe { Rotate = 1 });

        Assert.Equal((200, 300), (px.Width, px.Height));
        var (x, y) = Bright(px);
        Assert.True(x > 170 && y < 30, $"{x} {y}"); // top-left went to top-right
    }

    [Fact]
    public void Positive_straightening_turns_clockwise_like_CSS_rotate_and_keeps_the_frame_size()
    {
        // A mark right of center: turning clockwise (y pointing down) moves it down.
        var px = Renderer.Geometry(Marked(400, 300, 300, 140), new Recipe { Angle = 20 });

        Assert.Equal((400, 300), (px.Width, px.Height));
        var (_, y) = Bright(px);
        Assert.True(y > 175, $"{y}");
    }

    [Fact]
    public void A_crop_keeps_that_part_of_the_frame()
    {
        var px = Renderer.Geometry(Marked(400, 200, 190, 90), new Recipe { Crop = new CropRect(0.25, 0.25, 0.5, 0.5) });

        Assert.Equal((200, 100), (px.Width, px.Height));
        var (x, y) = Bright(px);
        Assert.InRange(x, 95, 110); // the mark at 190..210 lands at 90..110
        Assert.InRange(y, 45, 60);
    }

    [Fact]
    public void Geometry_normalizes_and_reports_its_output_size()
    {
        var r = new Recipe { Rotate = 5, Angle = 80, Crop = new CropRect(0, 0, 1, 1) }.Clamped();

        Assert.Equal(1, r.Rotate);
        Assert.Equal(45, r.Angle);
        Assert.Null(r.Crop); // the whole frame is no crop
        var c = new Recipe { Rotate = 1, Crop = new CropRect(0.1, 0.1, 0.5, 0.25) };
        Assert.Equal((1000, 1000), c.OutputSize(4000, 2000)); // turned to 2000×4000, then half the width, a quarter of the height
        Assert.Equal(4.0, c.DecodeFactor(4000, 2000), 3);
        Assert.NotEqual(new Recipe { Angle = 1 }.Hash, new Recipe { Angle = 2 }.Hash);
    }

    [Fact]
    public void A_cropped_render_is_decoded_big_enough_to_come_out_at_the_size_asked_for()
    {
        var path = Fixtures.Jpeg(_dir.File("a.jpg"), 1200, 800);
        var recipe = new Recipe { Crop = new CropRect(0.25, 0.25, 0.5, 0.5) };

        var px = Renderer.Render(path, recipe, 400, 1);

        Assert.Equal(400, px.LongEdge); // not 200: the crop was cut from an 800 px decode
    }

    [Fact]
    public void An_export_carries_the_crop_and_the_turn()
    {
        var src = Fixtures.Jpeg(_dir.File("in/b.jpg"), 900, 600);
        var folder = Directory.CreateDirectory(_dir.File("out")).FullName;
        var file = new PhotoFile(src, "fp", new Recipe { Rotate = 1, Crop = new CropRect(0, 0, 1, 0.5) });

        var written = Exporter.ExportOne(file, 1, new ExportRequest([1]), folder);

        using var img = Image.NewFromFile(written);
        Assert.Equal((600, 450), (img.Width, img.Height)); // turned to 600×900, top half kept
    }
}
