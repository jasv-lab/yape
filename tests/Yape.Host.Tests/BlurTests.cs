using Yape.Host.Develop;

namespace Yape.Host.Tests;

public sealed class BlurTests
{
    const int W = 400, H = 200;

    /// <summary>A fine checkerboard (detail a blur removes), with the left `brightLeft` px pure white.</summary>
    static Pixels Scene(int brightLeft = 0)
    {
        var data = new ushort[W * H * 3];
        for (var y = 0; y < H; y++)
            for (var x = 0; x < W; x++)
            {
                var v = (ushort)(x < brightLeft ? 65535 : ((x / 2 + y / 2) % 2 == 0 ? 50000 : 12000));
                for (var c = 0; c < 3; c++) data[(y * W + x) * 3 + c] = v;
            }
        return new Pixels(data, W, H);
    }

    /// <summary>Near (1) on the left half, far (0) on the right.</summary>
    static float Depth(int x, int y) => x < W / 2 ? 1f : 0f;

    /// <summary>How much detail is left in a region: the mean absolute step between neighbours.</summary>
    static double Detail(Pixels p, int x0, int x1)
    {
        double sum = 0;
        var n = 0;
        for (var y = 20; y < H - 20; y++)
            for (var x = x0; x < x1 - 1; x++)
            {
                sum += Math.Abs(p.Data[(y * W + x) * 3 + 1] - p.Data[(y * W + x + 1) * 3 + 1]);
                n++;
            }
        return sum / n;
    }

    static Pixels Blurred(Recipe r, Func<int, int, float>? subject = null, int brightLeft = 0)
    {
        var p = Scene(brightLeft);
        LensBlur.Apply(p, r.Clamped(), Depth, subject);
        return p;
    }

    [Fact]
    public void The_near_side_stays_sharp_the_far_side_goes_soft()
    {
        var before = Scene();
        var p = Blurred(new Recipe { Blur = 80 });

        // Automatic focus without a subject: the nearest things, here the left half — untouched, bit for bit.
        for (var y = 0; y < H; y++)
            for (var x = 0; x < W / 2 - 1; x++)
                Assert.Equal(before.Data[(y * W + x) * 3], p.Data[(y * W + x) * 3]);
        Assert.True(Detail(p, 260, 390) < Detail(before, 260, 390) * 0.2, $"{Detail(p, 260, 390)} vs {Detail(before, 260, 390)}");
    }

    [Fact]
    public void A_picked_focus_point_moves_the_sharp_side()
    {
        var before = Scene();
        var p = Blurred(new Recipe { Blur = 80, FocusX = 0.8, FocusY = 0.5 });

        Assert.Equal(Detail(before, 260, 390), Detail(p, 260, 390), 3);
        Assert.True(Detail(p, 20, 180) < Detail(before, 20, 180) * 0.2);
    }

    [Fact]
    public void A_sharp_bright_subject_doesnt_bleed_into_the_blur_beside_it()
    {
        // The left half is white and near (in focus); the right half is far. The blurred pixels right next to the
        // boundary average only blurry neighbours, so they come out like the rest of the blurred side, not lighter.
        var p = Blurred(new Recipe { Blur = 100 }, brightLeft: W / 2);
        double Mean(int x0, int x1)
        {
            double s = 0;
            var n = 0;
            for (var y = 20; y < H - 20; y++)
                for (var x = x0; x < x1; x++)
                {
                    s += p.Data[(y * W + x) * 3 + 1];
                    n++;
                }
            return s / n;
        }
        var nextToSubject = Mean(W / 2 + 2, W / 2 + 12);
        var farAway = Mean(300, 380);
        Assert.True(Math.Abs(nextToSubject - farAway) < 1500, $"{nextToSubject} vs {farAway}");
    }

    [Fact]
    public void The_subject_mask_keeps_the_subject_sharp_off_the_focus_depth()
    {
        // The subject sits in the far half; automatic focus takes its depth, and its mask keeps it sharp.
        var before = Scene();
        float Subject(int x, int y) => x is >= 250 and < 350 ? 1f : 0f;
        var p = Blurred(new Recipe { Blur = 80 }, Subject);

        Assert.Equal(Detail(before, 260, 340), Detail(p, 260, 340), 3);
        Assert.True(Detail(p, 20, 180) < Detail(before, 20, 180) * 0.2); // the near side is off the focus now
    }

    [Fact]
    public void No_blur_or_no_depth_leaves_the_pixels_alone()
    {
        var before = Scene();
        var p = Scene();
        LensBlur.Apply(p, new Recipe { Blur = 0 }, Depth, null);
        LensBlur.Apply(p, new Recipe { Blur = 80 }, null, null);
        Assert.Equal(before.Data, p.Data);
        Assert.Null(new Recipe { Blur = 10, FocusX = 0.5 }.Clamped().FocusX); // a focus point needs both coordinates
        Assert.Null(new Recipe { BlurRange = 15 }.Clamped().BlurRange);         // the default isn't stored
    }

    static ushort Enc(double linear) => (ushort)Math.Round(ColorLut.Encode(linear) * 65535);
    static double Lin(ushort v) => ColorLut.Decode(v / 65535.0);

    /// <summary>A dark near (left) half, and a far (right) half in linear light as `far` says.</summary>
    static Pixels Field(Func<int, int, double> far)
    {
        var data = new ushort[W * H * 3];
        for (var y = 0; y < H; y++)
            for (var x = 0; x < W; x++)
            {
                var v = x < W / 2 ? Enc(0.05) : Enc(far(x, y));
                for (var c = 0; c < 3; c++) data[(y * W + x) * 3 + c] = v;
            }
        return new Pixels(data, W, H);
    }

    static double LinearSum(Pixels p, int x0, int x1, int y0, int y1)
    {
        double s = 0;
        for (var y = y0; y < y1; y++)
            for (var x = x0; x < x1; x++) s += Lin(p.Data[(y * W + x) * 3 + 1]);
        return s;
    }

    [Fact]
    public void A_bright_area_isnt_lifted_into_clipped_white()
    {
        // Snow: the far half bright all over (0.85–0.95 linear, a fine texture). Lifting highlights there blew it out
        // to clipped white; it's lit, not a light, so it blurs to what it was on average.
        var before = Field((x, y) => (x / 2 + y / 2) % 2 == 0 ? 0.95 : 0.85);
        var p = Field((x, y) => (x / 2 + y / 2) % 2 == 0 ? 0.95 : 0.85);
        LensBlur.Apply(p, new Recipe { Blur = 100 }.Clamped(), Depth, null);

        var (b, a) = (LinearSum(before, 260, 390, 20, H - 20), LinearSum(p, 260, 390, 20, H - 20));
        Assert.True(Math.Abs(a / b - 1) < 0.02, $"{a / b:F3}× the light");
        for (var y = 20; y < H - 20; y++)
            for (var x = 260; x < 390; x++)
                Assert.True(p.Data[(y * W + x) * 3 + 1] < 65000, $"clipped at {x},{y}");
    }

    [Fact]
    public void A_small_light_still_opens_into_a_brighter_disc()
    {
        // A 3 px light on a dark far side: it stands out, so it's lifted — the blur spreads more light than it had.
        static double Far(int x, int y) => x is >= 300 and < 303 && y is >= 100 and < 103 ? 1.0 : 0.02;
        var before = Field(Far);
        var p = Field(Far);
        LensBlur.Apply(p, new Recipe { Blur = 100 }.Clamped(), Depth, null);

        var bg = 0.02 * 50 * 50;
        var (b, a) = (LinearSum(before, 276, 326, 76, 126) - bg, LinearSum(p, 276, 326, 76, 126) - bg);
        Assert.True(a > b * 2.5, $"{a:F2} vs {b:F2}");
    }

    [Fact]
    public void A_small_subject_depth_puts_behind_its_perch_still_gets_the_perch_in_focus()
    {
        // A bird (a small block) on top of a rock: the rock fills the frame below y = 110 and is near; above it is sky,
        // far. Depth gets the bird wrong — far, like the sky. Focus goes to the nearest things around the subject: the
        // rock stays sharp (the mask keeps the bird sharp), the sky blurs.
        var before = Scene();
        var p = Scene();
        float Depth(int x, int y) => y >= 110 ? 1f : 0f;
        float Bird(int x, int y) => x is >= 290 and < 310 && y is >= 90 and < 110 ? 1f : 0f;
        LensBlur.Apply(p, new Recipe { Blur = 80 }.Clamped(), Depth, Bird);

        double Rows(Pixels img, int y0, int y1)
        {
            double sum = 0;
            var n = 0;
            for (var y = y0; y < y1; y++)
                for (var x = 20; x < W - 21; x++)
                {
                    sum += Math.Abs(img.Data[(y * W + x) * 3 + 1] - img.Data[(y * W + x + 1) * 3 + 1]);
                    n++;
                }
            return sum / n;
        }
        Assert.Equal(Rows(before, 130, 190), Rows(p, 130, 190), 3);           // the rock
        Assert.True(Rows(p, 10, 70) < Rows(before, 10, 70) * 0.2);           // the sky
        for (var y = 90; y < 110; y++)                                        // the bird, pixel for pixel
            for (var x = 290; x < 310; x++)
                Assert.Equal(before.Data[(y * W + x) * 3], p.Data[(y * W + x) * 3]);
    }
}
