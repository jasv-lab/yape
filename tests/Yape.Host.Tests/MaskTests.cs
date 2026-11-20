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
}
