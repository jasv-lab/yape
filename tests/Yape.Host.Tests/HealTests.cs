using Yape.Host.Develop;

namespace Yape.Host.Tests;

public sealed class HealTests
{
    const ushort R0 = 2500, G0 = 3500, B0 = 14000;
    const double Sigma = 900;

    /// <summary>Aquarium water: dark blue with noise (seeded), w×h.</summary>
    static Pixels Water(int w, int h, int seed = 7)
    {
        var rnd = new Random(seed);
        var data = new ushort[w * h * 3];
        for (var i = 0; i < w * h; i++)
        {
            // Roughly Gaussian: the sum of three uniforms.
            double N() => (rnd.NextDouble() + rnd.NextDouble() + rnd.NextDouble() - 1.5) * 2 * Sigma;
            data[i * 3] = (ushort)Math.Clamp(R0 + N() * 0.4, 0, 65535);
            data[i * 3 + 1] = (ushort)Math.Clamp(G0 + N() * 0.5, 0, 65535);
            data[i * 3 + 2] = (ushort)Math.Clamp(B0 + N(), 0, 65535);
        }
        return new Pixels(data, w, h);
    }

    /// <summary>A soft white particle, like one floating out of focus.</summary>
    static void Speck(Pixels px, double cx, double cy, double r)
    {
        for (var y = (int)(cy - 2 * r); y <= cy + 2 * r; y++)
            for (var x = (int)(cx - 2 * r); x <= cx + 2 * r; x++)
            {
                if (x < 0 || y < 0 || x >= px.Width || y >= px.Height) continue;
                var a = Math.Exp(-((x - cx) * (x - cx) + (y - cy) * (y - cy)) / (2 * r * r / 2));
                var i = (y * px.Width + x) * 3;
                for (var c = 0; c < 3; c++) px.Data[i + c] = (ushort)Math.Clamp(px.Data[i + c] + a * 45000, 0, 65535);
            }
    }

    static double Blue(Pixels px, int x, int y) => px.Data[(y * px.Width + x) * 3 + 2];
    static double Red(Pixels px, int x, int y) => px.Data[(y * px.Width + x) * 3];

    /// <summary>Mean and spread of the blue channel in a disc.</summary>
    static (double Mean, double Std) Disc(Pixels px, double cx, double cy, double r)
    {
        var v = new List<double>();
        for (var y = (int)(cy - r); y <= cy + r; y++)
            for (var x = (int)(cx - r); x <= cx + r; x++)
                if ((x - cx) * (x - cx) + (y - cy) * (y - cy) <= r * r) v.Add(Blue(px, x, y));
        var mean = v.Average();
        return (mean, Math.Sqrt(v.Average(x => (x - mean) * (x - mean))));
    }

    static HealSpot SpotAt(Pixels px, double x, double y, double r) =>
        new() { X = (x + 0.5) / px.Width, Y = (y + 0.5) / px.Height, R = r / Math.Max(px.Width, px.Height) };

    [Fact]
    public void Heal_spots_round_trip_and_old_recipes_still_load()
    {
        var recipe = new Recipe
        {
            Exposure = 0.3,
            Heal = [new HealSpot { X = 0.25, Y = 0.5, R = 0.004 }, new HealSpot { X = 0.7, Y = 0.1, R = 0.01, Dx = 0.02, Dy = -0.01 }],
        }.Clamped();

        var back = Recipe.FromJson(recipe.ToJson())!;

        Assert.Equal(recipe, back);
        Assert.Equal(recipe.Hash, back.Hash);
        Assert.Contains("\"heal\"", recipe.ToJson());
        Assert.False(back.Heal![0].HasSource);
        Assert.Equal((0.02, -0.01), (back.Heal[1].Dx!.Value, back.Heal[1].Dy!.Value));

        // A recipe from before spot heal has none, and an empty list is no edit at all.
        var old = Recipe.FromJson("""{"version":1,"exposure":0.5,"masks":[{"kind":"radial","cx":0.5,"cy":0.5,"rx":0.2,"ry":0.2,"exposure":1}]}""")!;
        Assert.Null(old.Heal);
        Assert.Equal(0.5, old.Exposure);
        Assert.True(new Recipe { Heal = [] }.Clamped().IsNeutral);
        Assert.DoesNotContain("heal", new Recipe { Exposure = 1, Heal = [] }.Clamped().ToJson());

        // Clamped: inside the photo, a sane radius, a source only with both offsets, a cap on the count.
        var odd = new HealSpot { X = 1.4, Y = -2, R = 3, Dx = 0.1 }.Clamped();
        Assert.Equal((1.0, 0.0, 0.1), (odd.X, odd.Y, odd.R));
        Assert.False(odd.HasSource);
        Assert.Equal(HealSpot.Max, new Recipe { Heal = Enumerable.Repeat(new HealSpot { X = 0.5, Y = 0.5, R = 0.01 }, HealSpot.Max + 50).ToArray() }
            .Clamped().Heal!.Length);
    }

    [Fact]
    public void A_speck_on_dark_noisy_water_is_healed_cleanly_and_the_rest_is_untouched()
    {
        var px = Water(240, 160);
        Speck(px, 120, 80, 3);
        var before = (ushort[])px.Data.Clone();
        Assert.True(Disc(px, 120, 80, 2).Mean > B0 + 20000);

        var healed = Renderer.Apply(px, new Recipe { Heal = [SpotAt(px, 120, 80, 9)] }.Clamped(), 1);

        // The input (a preview's shared proxy) isn't written.
        Assert.Equal(before, px.Data);
        // The speck is gone: the middle is water again, as noisy as water (a copied patch, not a smudge).
        var (mean, std) = Disc(healed, 120, 80, 4);
        Assert.InRange(mean, B0 - 3 * Sigma / 2, B0 + 3 * Sigma / 2);
        Assert.InRange(std, Sigma * 0.4, Sigma * 1.6);
        Assert.InRange(Red(healed, 120, 80), R0 - 2000, R0 + 2000);
        // Outside the spot, nothing changed.
        for (var y = 0; y < 160; y++)
            for (var x = 0; x < 240; x++)
                if ((x - 120) * (x - 120) + (y - 80) * (y - 80) > 10 * 10)
                    Assert.Equal(before[(y * 240 + x) * 3 + 2], healed.Data[(y * 240 + x) * 3 + 2]);
    }

    [Fact]
    public void The_automatic_source_skips_a_patch_with_its_own_speck_and_an_explicit_one_is_used_as_given()
    {
        // A crowd: specks all round the one being healed, a few radii away.
        var px = Water(240, 160, seed: 3);
        Speck(px, 120, 80, 2.5);
        foreach (var (dx, dy) in new[] { (24, 0), (-24, 0), (0, 22), (17, 17), (-17, -17), (30, -12) }) Speck(px, 120 + dx, 80 + dy, 2.5);

        var auto = Renderer.Apply(px, new Recipe { Heal = [SpotAt(px, 120, 80, 8)] }.Clamped(), 1);
        Assert.InRange(Disc(auto, 120, 80, 4).Mean, B0 - 3 * Sigma / 2, B0 + 3 * Sigma / 2);

        // Told to copy from the speck 24 px to the right, it does (that's the user's call).
        var spot = SpotAt(px, 120, 80, 8) with { Dx = 24.0 / 240, Dy = 0 };
        var told = Renderer.Apply(px, new Recipe { Heal = [spot] }.Clamped(), 1);
        Assert.True(Disc(told, 120, 80, 2).Mean > B0 + 15000);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(2, 12)]
    [InlineData(3, -20)]
    [InlineData(1, 33)]
    public void The_frame_maps_there_and_back(int rotate, double angle)
    {
        var recipe = new Recipe { Rotate = rotate, Angle = angle, Crop = new CropRect(0.1, 0.2, 0.6, 0.5) }.Clamped();
        var frame = new HealFrame(recipe, 300, 170);
        var rnd = new Random(rotate * 100 + (int)angle);
        for (var k = 0; k < 50; k++)
        {
            double u = rnd.NextDouble(), v = rnd.NextDouble();
            var (x, y) = frame.ToRender(u, v);
            var (u2, v2) = frame.ToOriginal(x, y);
            Assert.InRange(u2 - u, -1e-9, 1e-9);
            Assert.InRange(v2 - v, -1e-9, 1e-9);

            double dx = rnd.NextDouble() - 0.5, dy = rnd.NextDouble() - 0.5;
            var (rx, ry) = frame.VectorToRender(dx, dy);
            var (dx2, dy2) = frame.VectorToOriginal(rx, ry);
            Assert.InRange(dx2 - dx, -1e-9, 1e-9);
            Assert.InRange(dy2 - dy, -1e-9, 1e-9);
            // Lengths are kept: a long-edge unit is the frame's long edge in render px.
            Assert.InRange(Math.Sqrt(rx * rx + ry * ry) - Math.Sqrt(dx * dx + dy * dy) * frame.Scale, -1e-6, 1e-6);
        }
    }

    [Fact]
    public void A_spot_stays_on_its_speck_through_turns_straightening_and_crop()
    {
        // 400×200 upright; the speck at (300, 60). Spots are kept in the original's terms, so the same spot heals
        // it whatever the geometry — libvips does the turning, the spot follows by HealFrame's math.
        var px = Water(400, 200, seed: 11);
        Speck(px, 300, 60, 3);
        var spot = SpotAt(px, 300, 60, 10);
        foreach (var geometry in new[]
                 {
                     new Recipe(),
                     new Recipe { Rotate = 1 },
                     new Recipe { Rotate = 2, Crop = new CropRect(0, 0, 0.6, 0.9) },
                     new Recipe { Angle = 15, Crop = new CropRect(0.1, 0.1, 0.8, 0.8) },
                     new Recipe { Rotate = 3, Angle = -8, Crop = new CropRect(0.15, 0.05, 0.7, 0.85) },
                 })
        {
            var plain = Renderer.Apply(px, geometry.Clamped(), 1);
            var healed = Renderer.Apply(px, (geometry with { Heal = [spot] }).Clamped(), 1);
            // Where the speck landed: the brightest pixel without the heal.
            var (bx, by, peak) = (0, 0, 0.0);
            for (var y = 0; y < plain.Height; y++)
                for (var x = 0; x < plain.Width; x++)
                    if (Red(plain, x, y) > peak) (bx, by, peak) = (x, y, Red(plain, x, y));
            Assert.True(peak > R0 + 20000, $"{geometry.ToJson()}: speck visible ({peak})");
            Assert.True(Red(healed, bx, by) < R0 + 4000, $"{geometry.ToJson()}: healed at ({bx}, {by}) = {Red(healed, bx, by)}");
        }
    }

    [Fact]
    public void Finding_specks_proposes_the_particles_in_the_water_and_leaves_the_fish_alone()
    {
        var px = Water(640, 420, seed: 5);
        // The "fish": a bright, striped body with a catchlight eye — bright small things that aren't specks.
        for (var y = 150; y < 270; y++)
            for (var x = 200; x < 420; x++)
            {
                var i = (y * 640 + x) * 3;
                var stripe = (x / 9) % 2 == 0;
                px.Data[i] = (ushort)(stripe ? 52000 : 30000);
                px.Data[i + 1] = (ushort)(stripe ? 26000 : 12000);
                px.Data[i + 2] = 6000;
            }
        Speck(px, 240, 190, 2);  // the eye's catchlight
        var specks = new List<(double X, double Y)>();
        var rnd = new Random(9);
        while (specks.Count < 24)
        {
            double x = 20 + rnd.NextDouble() * 600, y = 20 + rnd.NextDouble() * 380;
            if (x > 170 && x < 450 && y > 120 && y < 300) continue;
            if (specks.Any(s => Math.Abs(s.X - x) + Math.Abs(s.Y - y) < 30)) continue;
            specks.Add((x, y));
            Speck(px, x, y, 1.5 + rnd.NextDouble() * 1.5);
        }

        var found = Heal.FindSpecks(px, 50);

        var hits = specks.Count(s => found.Any(f => Math.Abs(f.X - s.X) < 3 && Math.Abs(f.Y - s.Y) < 3 && f.R > 2.5));
        Assert.True(hits >= 22, $"found {hits} of {specks.Count} specks");
        Assert.DoesNotContain(found, f => f.X > 190 && f.X < 430 && f.Y > 140 && f.Y < 280);
        Assert.True(found.Count <= specks.Count + 3, $"{found.Count} proposals for {specks.Count} specks");

        // Fewer at a lower sensitivity, never more.
        Assert.True(Heal.FindSpecks(px, 0).Count <= found.Count);

        // Proposals come with sources, and healing them clears the water.
        var proposals = Heal.Propose(px, Recipe.Neutral, 50);
        Assert.All(proposals, p => Assert.True(p.HasSource));
        var clean = Renderer.Apply(px, new Recipe { Heal = proposals }.Clamped(), 1);
        foreach (var (x, y) in specks)
            Assert.True(Disc(clean, x, y, 1.5).Mean < B0 + 4000, $"speck at ({x:0}, {y:0}) left: {Disc(clean, x, y, 1.5).Mean:0}");
    }
}
