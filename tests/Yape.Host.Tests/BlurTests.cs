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
}
