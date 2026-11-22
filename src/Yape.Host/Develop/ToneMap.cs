namespace Yape.Host.Develop;

/// <summary>
/// HDR from one photo (docs/design.md §6, *Single-photo HDR*): local tone mapping. Brightness is split, in log space,
/// into a smooth base — the big areas of light and shade — and the detail on top of it; the base's extremes are
/// pulled toward its average (bright skies down, dark foregrounds up, midtones left nearly alone) and the detail
/// kept, slightly lifted. The base comes from a
/// guided filter guided by the brightness itself, so big edges (a horizon, a window frame) stay where they are and
/// don't halo. It can only rearrange what the photo holds: clipped highlights stay white (pulled down they'd just
/// turn flat gray) — a 16-bit TIFF from a raw converter has much more to work with than a JPEG.
/// </summary>
public static class ToneMap
{
    /// <summary>The base's scale: windows about 3 % of the long edge.</summary>
    const double RadiusShare = 0.03;
    /// <summary>
    /// Brightness steps beyond about ×1.15 (log² 0.02) count as edges and stay sharp in the base. Looser (0.1) let a
    /// cloud's ×2.4 edge blur into the base, which drew a halo: bright rims, darker middles.
    /// </summary>
    const float Eps = 0.02f;
    /// <summary>Where compression bites, in natural-log units from the average: ~1.7 stops.</summary>
    const float Knee = 1.2f;

    /// <summary>Applies `amount` (0…1) of tone compression to the 16-bit sRGB pixels, in place.</summary>
    public static void Apply(Pixels px, double amount)
    {
        if (amount <= 0) return;
        var (w, h) = (px.Width, px.Height);
        var n = w * h;
        var lin = LensBlur.ToLinear;

        var L = new float[n];
        Parallel.For(0, h, y =>
        {
            for (var i = y * w; i < (y + 1) * w; i++)
            {
                var k = i * 3;
                var lum = 0.2126f * lin[px.Data[k]] + 0.7152f * lin[px.Data[k + 1]] + 0.0722f * lin[px.Data[k + 2]];
                L[i] = MathF.Log(lum + 1e-4f);
            }
        });

        // Self-guided filter (the guide is L itself), coefficients at reduced resolution — the fast guided filter.
        var r = Math.Max(2, (int)(RadiusShare * Math.Max(w, h)));
        var sub = Math.Clamp(r / 4, 1, 8);
        var (lw, lh) = ((w + sub - 1) / sub, (h + sub - 1) / sub);
        var lr = Math.Max(1, r / sub);
        var low = Filters.Down(L, w, h, sub);
        var sq = new float[low.Length];
        for (var i = 0; i < low.Length; i++) sq[i] = low[i] * low[i];
        var mean = Filters.Box(low, lw, lh, lr);
        var corr = Filters.Box(sq, lw, lh, lr);
        var a = new float[low.Length];
        var b = new float[low.Length];
        for (var i = 0; i < low.Length; i++)
        {
            var variance = corr[i] - mean[i] * mean[i];
            a[i] = variance / (variance + Eps);
            b[i] = mean[i] - a[i] * mean[i];
        }
        var ma = Filters.Box(a, lw, lh, lr);
        var mb = Filters.Box(b, lw, lh, lr);

        // The base's average, the pivot it's compressed around (a sample is plenty).
        double sum = 0;
        var count = 0;
        for (var i = 0; i < low.Length; i += 7)
        {
            sum += mean[i];
            count++;
        }
        var mid = (float)(sum / count);
        var strength = (float)amount;
        // A light touch: more lifts a JPEG's ringing around edges with the detail.
        var lift = (float)(1 + 0.12 * amount);

        var enc = LensBlur.ToEncoded;
        Parallel.For(0, h, y =>
        {
            for (var x = 0; x < w; x++)
            {
                var i = y * w + x;
                var baseL = Filters.Up(ma, lw, lh, sub, x, y) * L[i] + Filters.Up(mb, lw, lh, sub, x, y);
                var detail = L[i] - baseL;
                // Small departures from the average (midtones) stay nearly as they are, big ones (deep shadow, bright
                // sky) are pulled in hard: δ / (1 + |δ| / Knee), faded in by the amount. Squeezing every difference
                // alike flattened the whole photo — a phone's already tone-mapped JPEG came out washed out.
                var delta = baseL - mid;
                var compressed = delta / (1 + MathF.Abs(delta) / Knee);
                var target = mid + delta + (compressed - delta) * strength + detail * lift;
                // Capped: deep shadows lifted 8× already show their noise.
                var gain = Math.Clamp(MathF.Exp(target - L[i]), 0.2f, 8f);
                var k = i * 3;
                // Clipped highlights hold no detail to bring back: pulled down they'd only turn flat gray. Areas whose
                // base is that bright stay white, fading in from just below. Judged on the smooth base, not the pixel,
                // or JPEG noise around the threshold would speckle the edges of every bright cloud.
                var area = MathF.Exp(baseL);
                if (gain < 1 && area > 0.75f)
                {
                    var keep = (float)Filters.Smooth((area - 0.75) / 0.2);
                    gain += (1 - gain) * keep;
                }
                for (var c = 0; c < 3; c++)
                    px.Data[k + c] = enc[Math.Clamp((int)(lin[px.Data[k + c]] * gain * 65535 + 0.5f), 0, 65535)];
            }
        });
    }
}
