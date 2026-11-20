using Yape.Host.Ai;
using Yape.Host.Develop;

namespace Yape.Host.Tests;

public sealed class MaskTests
{
    /// <summary>A flat mid-gray w×h frame.</summary>
    static Pixels Gray(int w, int h)
    {
        var data = new ushort[w * h * 3];
        Array.Fill(data, (ushort)20000);
        return new Pixels(data, w, h);
    }

    static int At(Pixels px, int x, int y) => px.Data[(y * px.Width + x) * 3 + 1];

    static void Near(int expected, int actual, int tolerance) =>
        Assert.True(Math.Abs(expected - actual) <= tolerance, $"expected {expected} ± {tolerance}, got {actual}");

    static readonly Mask Spot = new() { Kind = Mask.Radial, Cx = 0.5, Cy = 0.5, Rx = 0.2, Ry = 0.2, Feather = 20, Exposure = 1 };

    [Fact]
    public void A_radial_mask_brightens_inside_and_leaves_the_rest()
    {
        var src = Gray(400, 200);
        var out1 = Renderer.Apply(src, new Recipe { Masks = [Spot] }.Clamped(), 1);

        Assert.True(At(out1, 200, 100) > 26000, $"center {At(out1, 200, 100)}");  // +1 EV
        Near(20000, At(out1, 5, 5), 40);                                      // corner untouched
        // Radii are fractions of the frame's width and height: 0.2 × 400 = 80 px across, 0.2 × 200 = 40 px up.
        Assert.True(At(out1, 200 + 70, 100) > 20500);
        Near(20000, At(out1, 200, 100 + 45), 40);
    }

    [Fact]
    public void Inverted_it_works_outside_and_the_inside_stays()
    {
        var out1 = Renderer.Apply(Gray(400, 200), new Recipe { Masks = [Spot with { Invert = true, Exposure = -1 }] }.Clamped(), 1);

        Near(20000, At(out1, 200, 100), 40);
        Assert.True(At(out1, 5, 5) < 15000);  // −1 EV: 0.305 encoded → ~0.21
    }

    [Fact]
    public void A_linear_mask_fades_from_its_start_to_its_end()
    {
        var sky = new Mask { Kind = Mask.Linear, X1 = 0.5, Y1 = 0.2, X2 = 0.5, Y2 = 0.6, Exposure = -1 };
        var out1 = Renderer.Apply(Gray(300, 300), new Recipe { Masks = [sky] }.Clamped(), 1);

        var top = At(out1, 150, 10);
        var mid = At(out1, 150, 120);
        var bottom = At(out1, 150, 290);
        Assert.True(top < mid && mid < bottom, $"{top} {mid} {bottom}");
        Near(20000, bottom, 40);
    }

    [Fact]
    public void Overlapping_masks_add_up_and_follow_the_global_sliders()
    {
        var one = Renderer.Apply(Gray(200, 200), new Recipe { Masks = [Spot with { Exposure = 0.5 }] }.Clamped(), 1);
        var two = Renderer.Apply(Gray(200, 200), new Recipe { Masks = [Spot with { Exposure = 0.5 }, Spot with { Exposure = 0.5 }] }.Clamped(), 1);
        Assert.True(At(two, 100, 100) > At(one, 100, 100) + 2000);

        // Outside the mask, the global edit alone; inside, the global edit plus the mask's.
        var global = Renderer.Apply(Gray(200, 200), new Recipe { Exposure = 0.5 }.Clamped(), 1);
        var both = Renderer.Apply(Gray(200, 200), new Recipe { Exposure = 0.5, Masks = [Spot with { Exposure = 0.5 }] }.Clamped(), 1);
        var oneEv = Renderer.Apply(Gray(200, 200), new Recipe { Exposure = 1 }.Clamped(), 1);
        Near(At(global, 3, 3), At(both, 3, 3), 40);
        Near(At(oneEv, 100, 100), At(both, 100, 100), 80);
    }

    [Fact]
    public void Cropping_doesnt_move_a_mask()
    {
        // The spot sits in the frame's middle. Crop the right half away: the spot is at the crop's right edge.
        var full = Renderer.Apply(Gray(400, 200), new Recipe { Masks = [Spot] }.Clamped(), 1);
        var cropped = Renderer.Apply(Gray(400, 200), new Recipe { Crop = new CropRect(0, 0, 0.5, 1), Masks = [Spot] }.Clamped(), 1);

        Assert.Equal((200, 200), (cropped.Width, cropped.Height));
        Near(At(full, 199, 100), At(cropped, 199, 100), 60);
        Near(At(full, 150, 100), At(cropped, 150, 100), 60);
    }

    [Fact]
    public void Masks_round_trip_and_compare_by_value()
    {
        var recipe = new Recipe { Contrast = 10, Masks = [Spot, new Mask { Kind = "LINEAR", X1 = 0.5, Y1 = 0, X2 = 0.5, Y2 = 0.5, Temp = -20 }] }.Clamped();

        var back = Recipe.FromJson(recipe.ToJson())!;

        Assert.Equal(recipe, back);
        Assert.Equal(recipe.Hash, back.Hash);
        Assert.Equal(Mask.Linear, back.Masks![1].Kind);
        Assert.Contains("\"masks\"", recipe.ToJson());
        Assert.True(new Recipe { Masks = [] }.Clamped().IsNeutral);
        Assert.Equal(Mask.Max, new Recipe { Masks = Enumerable.Repeat(Spot, 40).ToArray() }.Clamped().Masks!.Length);
        Assert.Equal(5, new Mask { Exposure = 9 }.Clamped().Exposure);
    }

    /// <summary>A "subject" covering the left half of the upright original.</summary>
    static readonly AiMaskMap LeftHalf = new(Enumerable.Range(0, 64 * 64).Select(i => (byte)(i % 64 < 32 ? 255 : 0)).ToArray(), 64, 64);

    static Pixels Ai(Recipe r, int w = 400, int h = 200) =>
        Renderer.Apply(Gray(w, h), (r with { Masks = [new Mask { Kind = Mask.Subject, Exposure = 1 }] }).Clamped(), 1,
            ai: kind => kind == Mask.Subject ? LeftHalf : null);

    [Fact]
    public void An_ai_mask_follows_the_photo_through_turns_straightening_and_crop()
    {
        // Upright: the left half brightens.
        var plain = Ai(new Recipe());
        Assert.True(At(plain, 50, 100) > 26000);
        Near(20000, At(plain, 350, 100), 40);

        // Turned 90° clockwise, the original's left edge is at the top.
        var turned = Ai(new Recipe { Rotate = 1 });
        Assert.Equal((200, 400), (turned.Width, turned.Height));
        Assert.True(At(turned, 100, 50) > 26000);
        Near(20000, At(turned, 100, 350), 40);
        // …and 270°, at the bottom.
        var back = Ai(new Recipe { Rotate = 3 });
        Assert.True(At(back, 100, 350) > 26000);
        Near(20000, At(back, 100, 50), 40);

        // Cropped to the right half: nothing of the subject is left.
        var cropped = Ai(new Recipe { Crop = new CropRect(0.5, 0, 0.5, 1) });
        Near(20000, At(cropped, 150, 100), 40);

        // Straightened: the mask must turn exactly as libvips turns the pixels. The photo's left half is bright and
        // the mask covers that same half (darkening it), so after turning, bright pixels are all masked
        // (≈ 44k, not 60k) and dark ones all untouched — wherever the boundary went.
        var halves = new ushort[400 * 200 * 3];
        for (var i = 0; i < 400 * 200; i++)
            for (var c = 0; c < 3; c++)
                halves[i * 3 + c] = (ushort)(i % 400 < 200 ? 60000 : 8000);
        var tilted = Renderer.Apply(new Pixels(halves, 400, 200),
            new Recipe { Angle = 30, Masks = [new Mask { Kind = Mask.Subject, Exposure = -1 }] }.Clamped(), 1, ai: _ => LeftHalf);
        int unmaskedBright = 0, touchedDark = 0, bright = 0;
        for (var y = 20; y < 180; y++)
            for (var x = 60; x < 340; x++)
            {
                var v = At(tilted, x, y);
                if (v > 58000) unmaskedBright++;
                if (v > 30000) bright++;
                if (v is > 9000 and < 30000) touchedDark++;
            }
        Assert.True(bright > 10000, $"bright {bright}");
        // Only the boundary's few anti-aliased pixels may disagree.
        Assert.True(unmaskedBright < 300, $"unmasked bright {unmaskedBright}");
        Assert.True(touchedDark < 600, $"in between {touchedDark}");
        // And the boundary did tilt: clockwise, its top went right.
        Assert.True(At(tilted, 215, 40) > 30000 && At(tilted, 185, 160) < 30000);
    }

    [Fact]
    public void Without_its_map_an_ai_mask_does_nothing_and_inverted_it_is_the_background()
    {
        var none = Renderer.Apply(Gray(100, 100), new Recipe { Masks = [new Mask { Kind = Mask.Sky, Exposure = 1 }] }.Clamped(), 1);
        Near(20000, At(none, 50, 50), 40);

        var background = Renderer.Apply(Gray(400, 200),
            new Recipe { Masks = [new Mask { Kind = Mask.Subject, Invert = true, Exposure = -1 }] }.Clamped(), 1, ai: _ => LeftHalf);
        Near(20000, At(background, 50, 100), 40);
        Assert.True(At(background, 350, 100) < 15000);

        // AI masks keep no geometry.
        Assert.Equal(new Mask { Kind = Mask.Sky, Invert = true }, new Mask { Kind = "SKY", Cx = 0.3, Rx = 0.4, Invert = true }.Clamped());
    }
}
