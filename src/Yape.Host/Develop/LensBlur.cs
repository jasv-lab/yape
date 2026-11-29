namespace Yape.Host.Develop;

/// <summary>
/// Background blur (docs/design.md §6, *Background blur*): a lens's shallow depth of field, faked from a depth map.
///
/// How far out of focus each pixel is (its circle of confusion, CoC, in px) comes from the depth model's relative
/// inverse depth — what a lens's blur grows with — minus the depth at the focus: a point the user picked, or by
/// default the subject (its mask, when there is one, also keeps it sharp), or else the nearest things in view.
///
/// The blur itself is layered: a few disc blurs of growing radius, each done at a resolution where the disc is
/// ≤ 6 px (so a 100 px blur on an export costs about what a 10 px one does on a preview), then blended per pixel
/// by its CoC. Each layer averages only pixels that are themselves at least that blurry (normalized convolution):
/// a sharp subject doesn't smear into the blurred background around it, the halo that gives fake bokeh away.
/// All in linear light, with highlights lifted before blurring, so bright points open into discs.
/// </summary>
public static class LensBlur
{
    const int Levels = 4;
    /// <summary>The largest blur, as a share of the long edge, at Blur 100.</summary>
    const double MaxShare = 0.025;
    const int MaxLowRadius = 6;

    internal static readonly float[] ToLinear = Enumerable.Range(0, 65536).Select(i => (float)ColorLut.Decode(i / 65535.0)).ToArray();
    internal static readonly ushort[] ToEncoded = Enumerable.Range(0, 65536)
        .Select(i => (ushort)Math.Clamp((int)(ColorLut.Encode(i / 65535.0) * 65535 + 0.5), 0, 65535)).ToArray();

    /// <summary>
    /// Blurs `px` in place. `depth` and `subject` give 0…1 at a render pixel (null: not available); with no depth
    /// there's nothing to go on and nothing happens.
    /// </summary>
    public static void Apply(Pixels px, Recipe recipe, Func<int, int, float>? depth, Func<int, int, float>? subject)
    {
        if (recipe.Blur <= 0 || depth is null) return;
        var (w, h) = (px.Width, px.Height);
        var n = w * h;
        var rmax = (float)(recipe.Blur / 100 * MaxShare * Math.Max(w, h));
        if (rmax < 0.75f) return;

        var d = new float[n];
        Parallel.For(0, h, y =>
        {
            for (var x = 0; x < w; x++) d[y * w + x] = depth(x, y);
        });
        var auto = recipe.FocusX is null || recipe.FocusY is null;
        float[]? alpha = null;
        if (auto && subject is not null)
        {
            alpha = new float[n];
            Parallel.For(0, h, y =>
            {
                for (var x = 0; x < w; x++) alpha[y * w + x] = subject(x, y);
            });
        }
        var focus = FocusDepth(recipe, d, alpha, w, h);
        var band = (float)((recipe.BlurRange ?? 15) / 100 * 0.5);

        var coc = new float[n];
        for (var i = 0; i < n; i++)
        {
            var c = rmax * Math.Clamp((Math.Abs(d[i] - focus) - band) / 0.4f, 0, 1);
            coc[i] = alpha is null ? c : c * (1 - alpha[i]);
        }

        // Linear light; the blurred layers get highlights lifted (a sensor clips them, a lens doesn't) — but only
        // highlights small next to the blur, a light or a glint well brighter than what's around it: those are what
        // open into discs. A bright area (snow, an overcast sky) is lit, not a light; lifting it only blows it out,
        // and smears that light over everything darker in it.
        var lin = new float[n * 3];
        var lifted = new float[n * 3];
        var lums = new float[n];
        Parallel.For(0, h, y =>
        {
            for (var x = 0; x < w; x++)
            {
                var i = y * w + x;
                float r = ToLinear[px.Data[i * 3]], g = ToLinear[px.Data[i * 3 + 1]], b = ToLinear[px.Data[i * 3 + 2]];
                lin[i * 3] = r;
                lin[i * 3 + 1] = g;
                lin[i * 3 + 2] = b;
                lums[i] = 0.2126f * r + 0.7152f * g + 0.0722f * b;
            }
        });
        var (around, af, aw) = LocalMean(lums, w, h, rmax);
        Parallel.For(0, h, y =>
        {
            for (var x = 0; x < w; x++)
            {
                var i = y * w + x;
                var lum = lums[i];
                var t = Math.Clamp((lum - 0.75f) / 0.25f, 0, 1);
                // How much it stands out: none at 1.5× its surroundings, fully from 3×.
                var q = lum / Math.Max(around[y / af * aw + x / af], 0.01f);
                var s = Math.Clamp((q - 1.5f) / 1.5f, 0, 1);
                var lift = 1 + 3 * t * t * s;
                float r = lin[i * 3], g = lin[i * 3 + 1], b = lin[i * 3 + 2];
                lifted[i * 3] = r * lift;
                lifted[i * 3 + 1] = g * lift;
                lifted[i * 3 + 2] = b * lift;
            }
        });

        var layers = new float[Levels + 1][];
        for (var k = 1; k <= Levels; k++)
            layers[k] = Layer(lifted, coc, w, h, rmax * k / Levels);

        Parallel.For(0, h, y =>
        {
            for (var x = 0; x < w; x++)
            {
                var i = y * w + x;
                var t = coc[i] / rmax * Levels;
                if (t < 0.02f) continue; // in focus: untouched, bit for bit
                var k0 = Math.Min((int)t, Levels - 1);
                var f = Math.Clamp(t - k0, 0, 1);
                for (var c = 0; c < 3; c++)
                {
                    var lo = k0 == 0 ? lin[i * 3 + c] : layers[k0][i * 3 + c];
                    var hi = layers[k0 + 1][i * 3 + c];
                    var v = lo + (hi - lo) * f;
                    px.Data[i * 3 + c] = ToEncoded[Math.Clamp((int)(v * 65535 + 0.5f), 0, 65535)];
                }
            }
        });
    }

    /// <summary>
    /// The mean of `v` within about `radius` of each pixel, coarse: at 1/f resolution (a block of f × f px per value,
    /// look it up at [y / f * w' + x / f]), so it costs the same whatever the radius.
    /// </summary>
    static (float[] Mean, int F, int W) LocalMean(float[] v, int w, int h, float radius)
    {
        var f = Math.Max(1, (int)(radius / 4));
        var (lw, lh) = ((w + f - 1) / f, (h + f - 1) / f);
        var block = new float[lw * lh];
        Parallel.For(0, lh, ly =>
        {
            for (var lx = 0; lx < lw; lx++)
            {
                double s = 0;
                var c = 0;
                for (var y = ly * f; y < Math.Min(h, ly * f + f); y++)
                    for (var x = lx * f; x < Math.Min(w, lx * f + f); x++, c++) s += v[y * w + x];
                block[ly * lw + lx] = (float)(s / c);
            }
        });
        // A box of ±r blocks, from a summed-area table.
        var sat = new double[(lw + 1) * (lh + 1)];
        for (var y = 0; y < lh; y++)
            for (var x = 0; x < lw; x++)
                sat[(y + 1) * (lw + 1) + x + 1] = block[y * lw + x] + sat[y * (lw + 1) + x + 1] + sat[(y + 1) * (lw + 1) + x] - sat[y * (lw + 1) + x];
        var r = Math.Max(1, (int)Math.Round(radius / f));
        var mean = new float[lw * lh];
        Parallel.For(0, lh, y =>
        {
            int y0 = Math.Max(0, y - r), y1 = Math.Min(lh, y + r + 1);
            for (var x = 0; x < lw; x++)
            {
                int x0 = Math.Max(0, x - r), x1 = Math.Min(lw, x + r + 1);
                var s = sat[y1 * (lw + 1) + x1] - sat[y0 * (lw + 1) + x1] - sat[y1 * (lw + 1) + x0] + sat[y0 * (lw + 1) + x0];
                mean[y * lw + x] = (float)(s / ((y1 - y0) * (x1 - x0)));
            }
        });
        return (mean, f, lw);
    }

    /// <summary>The depth the lens is focused at.</summary>
    static float FocusDepth(Recipe recipe, float[] d, float[]? alpha, int w, int h)
    {
        if (recipe.FocusX is { } fx && recipe.FocusY is { } fy)
        {
            // The point is in the frame before the crop; find it in this render.
            var c = recipe.Crop ?? new CropRect(0, 0, 1, 1);
            var x = (int)Math.Round((fx - c.X) / c.W * w);
            var y = (int)Math.Round((fy - c.Y) / c.H * h);
            x = Math.Clamp(x, 0, w - 1);
            y = Math.Clamp(y, 0, h - 1);
            // The median of a small neighbourhood: a click on an edge shouldn't pick the wrong side by a pixel.
            var r = Math.Max(2, Math.Max(w, h) / 200);
            var near = new List<float>();
            for (var yy = Math.Max(0, y - r); yy <= Math.Min(h - 1, y + r); yy++)
                for (var xx = Math.Max(0, x - r); xx <= Math.Min(w - 1, x + r); xx++)
                    near.Add(d[yy * w + xx]);
            near.Sort();
            return near[near.Count / 2];
        }
        if (alpha is not null)
        {
            // The subject's own depth is unreliable when it's small against the sky (a bird on a rock comes out
            // behind its rock): focus on the nearest things in and around it — its box, grown by 30 % — so the rock
            // it stands on is sharp too. The subject mask keeps the subject itself sharp either way.
            int x0 = w, y0 = h, x1 = -1, y1 = -1;
            for (var y = 0; y < h; y += 2)
                for (var x = 0; x < w; x += 2)
                    if (alpha[y * w + x] > 0.5f)
                    {
                        x0 = Math.Min(x0, x); x1 = Math.Max(x1, x);
                        y0 = Math.Min(y0, y); y1 = Math.Max(y1, y);
                    }
            if (x1 >= 0)
            {
                var gx = Math.Max((x1 - x0) * 3 / 10, Math.Max(w, h) / 50);
                var gy = Math.Max((y1 - y0) * 3 / 10, Math.Max(w, h) / 50);
                (x0, y0, x1, y1) = (Math.Max(0, x0 - gx), Math.Max(0, y0 - gy), Math.Min(w - 1, x1 + gx), Math.Min(h - 1, y1 + gy));
                var step = Math.Max(1, (int)Math.Sqrt((x1 - x0) * (double)(y1 - y0) / 20000));
                var near = new List<float>();
                for (var y = y0; y <= y1; y += step)
                    for (var x = x0; x <= x1; x += step) near.Add(d[y * w + x]);
                near.Sort();
                return near[(int)(near.Count * 0.9)];
            }
        }
        // No subject: the nearest things in view (inverse depth: high = near), robust to a few outliers.
        var sample = new List<float>();
        for (var i = 0; i < d.Length; i += 13) sample.Add(d[i]);
        sample.Sort();
        return sample[(int)(sample.Count * 0.9)];
    }

    /// <summary>
    /// One layer: the image disc-blurred with radius `radius`, averaging only pixels whose own CoC is at least about
    /// that big, done at 1/f resolution so the disc is ≤ 6 px there, then scaled back up.
    /// </summary>
    static float[] Layer(float[] img, float[] coc, int w, int h, float radius)
    {
        var f = Math.Max(1, (int)Math.Ceiling(radius / MaxLowRadius));
        var (lw, lh) = ((w + f - 1) / f, (h + f - 1) / f);
        var r = radius / f;

        // Down: weighted sums of the colors and the weights.
        var sum = new float[lw * lh * 3];
        var wsum = new float[lw * lh];
        Parallel.For(0, lh, ly =>
        {
            for (var lx = 0; lx < lw; lx++)
            {
                float s0 = 0, s1 = 0, s2 = 0, ws = 0;
                for (var y = ly * f; y < Math.Min(h, ly * f + f); y++)
                    for (var x = lx * f; x < Math.Min(w, lx * f + f); x++)
                    {
                        var i = y * w + x;
                        var wt = Math.Clamp((coc[i] - radius * 0.3f) / (radius * 0.4f), 0, 1);
                        // A sliver of weight for everything: where nothing nearby is blurry, fall back to a plain blur.
                        wt = 0.002f + wt;
                        s0 += img[i * 3] * wt;
                        s1 += img[i * 3 + 1] * wt;
                        s2 += img[i * 3 + 2] * wt;
                        ws += wt;
                    }
                var k = ly * lw + lx;
                sum[k * 3] = s0;
                sum[k * 3 + 1] = s1;
                sum[k * 3 + 2] = s2;
                wsum[k] = ws;
            }
        });

        // The disc, with a soft rim a pixel wide.
        var ri = (int)Math.Ceiling(r);
        var taps = new List<(int Dx, int Dy, float W)>();
        for (var dy = -ri; dy <= ri; dy++)
            for (var dx = -ri; dx <= ri; dx++)
            {
                var wt = Math.Clamp(r + 0.5f - MathF.Sqrt(dx * dx + dy * dy), 0, 1);
                if (wt > 0) taps.Add((dx, dy, wt));
            }
        var tapArr = taps.ToArray();
        var low = new float[lw * lh * 3];
        Parallel.For(0, lh, ly =>
        {
            for (var lx = 0; lx < lw; lx++)
            {
                float s0 = 0, s1 = 0, s2 = 0, ws = 0;
                foreach (var (dx, dy, wt) in tapArr)
                {
                    var x = Math.Clamp(lx + dx, 0, lw - 1);
                    var y = Math.Clamp(ly + dy, 0, lh - 1);
                    var k = y * lw + x;
                    s0 += sum[k * 3] * wt;
                    s1 += sum[k * 3 + 1] * wt;
                    s2 += sum[k * 3 + 2] * wt;
                    ws += wsum[k] * wt;
                }
                var o = (ly * lw + lx) * 3;
                low[o] = s0 / ws;
                low[o + 1] = s1 / ws;
                low[o + 2] = s2 / ws;
            }
        });

        // Up: bilinear back to full size.
        var full = new float[w * h * 3];
        Parallel.For(0, h, y =>
        {
            var fy = Math.Clamp((y + 0.5f) / f - 0.5f, 0, lh - 1);
            var y0 = (int)fy;
            var y1 = Math.Min(y0 + 1, lh - 1);
            var ty = fy - y0;
            for (var x = 0; x < w; x++)
            {
                var fx = Math.Clamp((x + 0.5f) / f - 0.5f, 0, lw - 1);
                var x0 = (int)fx;
                var x1 = Math.Min(x0 + 1, lw - 1);
                var tx = fx - x0;
                for (var c = 0; c < 3; c++)
                {
                    var a = low[(y0 * lw + x0) * 3 + c] * (1 - tx) + low[(y0 * lw + x1) * 3 + c] * tx;
                    var b = low[(y1 * lw + x0) * 3 + c] * (1 - tx) + low[(y1 * lw + x1) * 3 + c] * tx;
                    full[(y * w + x) * 3 + c] = a + (b - a) * ty;
                }
            }
        });
        return full;
    }
}
