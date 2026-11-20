namespace Yape.Host.Develop;

/// <summary>
/// Auto (docs/design.md §6): a decent starting point from the photo's own statistics, written into the
/// recipe as ordinary slider values you can see and change. Deliberately gentle — it nudges, it doesn't
/// "style": a third of a gray-world white balance (a sunset or a candle-lit room really is warm), half the
/// way to a mid-gray median (night and low-key shots are meant to be dark), black and white points toward
/// the 0.5 % / 99.5 % percentiles, a little contrast. Every value is capped well inside its slider.
/// </summary>
public static class AutoTone
{
    public static Recipe Suggest(Pixels px)
    {
        var d = px.Data;
        var step = Math.Max(1, (int)Math.Sqrt(px.Width * (double)px.Height / 200_000));
        var lumas = new List<double>(220_000);
        double sr = 0, sg = 0, sb = 0;
        var n = 0;
        for (var y = 0; y < px.Height; y += step)
            for (var x = 0; x < px.Width; x += step)
            {
                var k = (y * px.Width + x) * 3;
                var r = ColorLut.Decode(d[k] / 65535.0);
                var g = ColorLut.Decode(d[k + 1] / 65535.0);
                var b = ColorLut.Decode(d[k + 2] / 65535.0);
                var l = 0.2126 * r + 0.7152 * g + 0.0722 * b;
                lumas.Add(ColorLut.Encode(l));
                // Gray world over the midtones only: blown highlights and black shadows say nothing about the light.
                if (l is > 0.02 and < 0.8)
                {
                    sr += r;
                    sg += g;
                    sb += b;
                    n++;
                }
            }
        if (lumas.Count == 0) return Recipe.Neutral;
        lumas.Sort();
        double P(double q) => lumas[Math.Clamp((int)(q * (lumas.Count - 1)), 0, lumas.Count - 1)];

        double temp = 0, tint = 0;
        if (n > 100 && sr > 0 && sb > 0 && sg > 0)
        {
            // Inverse of ColorLut's gains: R·2^(s·t) = B·2^(−s·t), G·2^(−s'·tint) = (R+B)/2.
            temp = 0.3 * 100 * Math.Log2(sb / sr) / (2 * ColorLut.TempStops);
            tint = 0.3 * -100 * Math.Log2((sr + sb) / 2 / sg) / ColorLut.TintStops;
        }

        // Exposure: half way from the median to middle gray (0.46 encoded ≈ 18 % reflectance), at most ±1 EV.
        var median = Math.Max(0.02, P(0.5));
        var ev = Math.Clamp(Math.Log2(ColorLut.Decode(0.46) / ColorLut.Decode(median)) * 0.5, -1, 1);
        var gain = Math.Pow(2, ev);

        // Black and white points from the percentiles, after that exposure.
        var lo = ColorLut.Encode(ColorLut.Decode(P(0.005)) * gain);
        var hi = ColorLut.Encode(ColorLut.Decode(P(0.995)) * gain);
        var blacks = Math.Clamp(-(lo - 0.01) / 0.15 * 100, -30, 20);
        var whites = Math.Clamp((1 - Math.Min(hi, 1.2) / 0.99) / 0.15 * 100, -40, 40);

        return new Recipe
        {
            Exposure = Math.Round(ev, 2),
            Temp = Math.Round(Math.Clamp(temp, -30, 30)),
            Tint = Math.Round(Math.Clamp(tint, -30, 30)),
            Blacks = Math.Round(blacks),
            Whites = Math.Round(whites),
            Contrast = 10,
            Vibrance = 10,
        };
    }
}
