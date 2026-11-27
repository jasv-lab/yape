using System.Runtime.CompilerServices;

namespace Yape.Host.Develop;

/// <summary>
/// Every per-pixel color operation of a recipe, compiled into one 3D LUT (docs/design.md §6): white
/// balance, exposure, the tone sliders, vibrance and saturation, gamut handling. Indexed by the source's
/// sRGB-encoded values and returning sRGB-encoded values, so applying it is one lookup per pixel however
/// many sliders moved — and the same LUT drives preview, thumbnails and export, so they can't disagree.
///
/// Inside, the math runs in linear light (exposure and white balance are multiplications there), the tone
/// curve on luminance in the perceptual (sRGB-encoded) domain so its sliders feel even, scaled back onto
/// RGB to keep hue, and color in OKLab, where changing chroma doesn't shift hue. Bringing what's left out of
/// range back into sRGB (the highlight rolloff) happens in OKLab too, at constant hue.
/// </summary>
public sealed class ColorLut
{
    /// <summary>33 nodes per axis (35,937 entries): with tetrahedral interpolation the error is well under one 8-bit step.</summary>
    public const int N = 33;

    readonly float[] _table; // ((r * N + g) * N + b) * 3

    ColorLut(float[] table) => _table = table;

    /// <summary>Stops each of red and blue move at Temp ±100; green at Tint ±100 (AutoTone inverts these).</summary>
    public const double TempStops = 0.5, TintStops = 0.35;

    // Rec.709 / sRGB luminance weights (linear light).
    const double WR = 0.2126, WG = 0.7152, WB = 0.0722;

    public static ColorLut Build(Recipe r)
    {
        var p = new Params(r);
        var table = new float[N * N * N * 3];
        var axis = new double[N];
        for (var i = 0; i < N; i++) axis[i] = Decode(i / (double)(N - 1));
        Parallel.For(0, N, ri =>
        {
            Span<double> o = stackalloc double[3];
            for (var gi = 0; gi < N; gi++)
                for (var bi = 0; bi < N; bi++)
                {
                    Eval(p, axis[ri], axis[gi], axis[bi], o);
                    var k = ((ri * N + gi) * N + bi) * 3;
                    table[k] = (float)o[0];
                    table[k + 1] = (float)o[1];
                    table[k + 2] = (float)o[2];
                }
        });
        return new ColorLut(table);
    }

    /// <summary>The recipe's per-pixel parameters, in the units the math uses.</summary>
    sealed class Params
    {
        public readonly double GainR, GainG, GainB;
        public readonly double BlackPoint, WhitePoint, Shadows, Highlights, Contrast, Saturation, Vibrance;
        public readonly Looks.ILook? Look;
        public readonly double LookAmount;

        public Params(Recipe r)
        {
            Look = Looks.LookCatalog.Get(r.Look);
            LookAmount = (r.LookAmount ?? 100) / 100;
            // Temperature moves red against blue (±1 stop apart at the ends), tint green against magenta
            // (±0.35 stop), normalized so the luminance of a neutral gray stays put (white balance shouldn't
            // change brightness).
            var gr = Math.Pow(2, TempStops * r.Temp / 100);
            var gb = Math.Pow(2, -TempStops * r.Temp / 100);
            var gg = Math.Pow(2, -TintStops * r.Tint / 100);
            var norm = WR * gr + WG * gg + WB * gb;
            var ev = Math.Pow(2, r.Exposure);
            GainR = gr / norm * ev;
            GainG = gg / norm * ev;
            GainB = gb / norm * ev;
            // Blacks −100 crushes the darkest 15 % to black, +100 lifts black to a faded gray; whites alike.
            BlackPoint = -0.15 * r.Blacks / 100;
            WhitePoint = 1 - 0.15 * r.Whites / 100;
            Shadows = r.Shadows / 100;
            Highlights = r.Highlights / 100;
            Contrast = r.Contrast / 100;
            Saturation = r.Saturation / 100;
            Vibrance = r.Vibrance / 100;
        }
    }

    static void Eval(Params p, double r, double g, double b, Span<double> o)
    {
        r *= p.GainR;
        g *= p.GainG;
        b *= p.GainB;

        // The look styles the corrected photo; its change is added in linear light, so what exposure pushed
        // past white survives for the highlights slider to bring back.
        if (p.Look is { } look && p.LookAmount > 0)
        {
            double er = Encode(Math.Clamp(r, 0, 1)), eg = Encode(Math.Clamp(g, 0, 1)), eb = Encode(Math.Clamp(b, 0, 1));
            double lr = er, lg = eg, lb = eb;
            look.Apply(ref lr, ref lg, ref lb);
            r += (Decode(lr) - Decode(er)) * p.LookAmount;
            g += (Decode(lg) - Decode(eg)) * p.LookAmount;
            b += (Decode(lb) - Decode(eb)) * p.LookAmount;
        }

        // Tone: on luminance, in the encoded (perceptual) domain; the ratio goes back onto RGB.
        var y = WR * r + WG * g + WB * b;
        double y2;
        if (y > 1e-9)
        {
            var x = Tone(p, Encode(y));
            y2 = x <= 0 ? 0 : Decode(x);
            var k = y2 / y;
            r *= k;
            g *= k;
            b *= k;
        }
        else
        {
            y2 = Decode(Math.Max(0, Tone(p, 0)));
            r = g = b = y2;
        }

        if (p.Saturation != 0 || p.Vibrance != 0) Chroma(p, ref r, ref g, ref b);

        IntoGamut(ref r, ref g, ref b);

        o[0] = Encode(Math.Clamp(r, 0, 1));
        o[1] = Encode(Math.Clamp(g, 0, 1));
        o[2] = Encode(Math.Clamp(b, 0, 1));
    }

    /// <summary>
    /// The tone curve, on encoded luminance x (which exposure can push past 1). Neutral sliders are the
    /// identity, so an untouched photo comes out exactly as it went in.
    /// </summary>
    static double Tone(Params p, double x)
    {
        x = (x - p.BlackPoint) / (p.WhitePoint - p.BlackPoint);

        if (p.Shadows != 0)
        {
            // A bump that peaks at a third of the range and fades out by the highlights.
            var t = Math.Clamp(x, 0, 1);
            x += p.Shadows * 0.3 * 6.75 * t * (1 - t) * (1 - t);
        }
        if (p.Highlights != 0)
        {
            var w = SmoothStep(0.35, 1.0, x);
            // Negative recovers: scales the bright part down, including what exposure pushed past white.
            // Positive brightens toward white without crossing it.
            x = p.Highlights < 0 ? x * (1 + p.Highlights * 0.35 * w) : x + p.Highlights * 0.25 * w * (1 - Math.Min(x, 1));
        }
        if (p.Contrast != 0)
        {
            // Toward (or away from) an S-curve around the middle.
            var t = Math.Clamp(x, 0, 1);
            var s = t * t * (3 - 2 * t);
            x += p.Contrast * 0.6 * (s - t);
        }
        return x;
    }

    /// <summary>Saturation scales chroma evenly; vibrance mostly the muted colors, leaving saturated ones be.</summary>
    static void Chroma(Params p, ref double r, ref double g, ref double b)
    {
        ToOkLab(r, g, b, out var L, out var A, out var B);
        var c = Math.Sqrt(A * A + B * B);
        var f = 1 + p.Saturation;
        if (p.Vibrance != 0) f *= 1 + p.Vibrance * (1 - Math.Min(c / 0.25, 1));
        f = Math.Max(0, f);
        FromOkLab(L, A * f, B * f, out r, out g, out b);
    }

    /// <summary>Chroma (OKLab) at which a color counts as half saturated for <see cref="IntoGamut"/>'s anchor.</summary>
    const double AnchorChroma = 0.05;

    /// <summary>
    /// The highlight rolloff and gamut mapping: brings an out-of-range linear color into sRGB at its own OKLab hue.
    /// The color slides in a straight line in OKLab's lightness–chroma plane, hue fixed, toward a gray anchor until
    /// it fits. For a near-gray the anchor is its own (clamped) lightness, so blown highlights go cleanly white and
    /// a gray maps exactly as plain clipping would. The more saturated the color, the nearer the anchor sits to
    /// mid-gray, so a vivid color pushed past white gives up lightness and keeps chroma: a hi-vis orange at +3 EV
    /// stays a bright orange instead of draining through salmon pink to white. (Pulling toward the luminance gray
    /// in linear RGB, the way this used to work, keeps lightness instead — and at luminance ≥ 1 that is white —
    /// and its path bends the hue: orange went pink on the way.) The same mapping catches colors a saturation
    /// boost pushed below zero, so a boosted blue sky stays blue rather than clipping toward cyan.
    /// </summary>
    static void IntoGamut(ref double r, ref double g, ref double b)
    {
        const double eps = 1e-9;
        var hi = Math.Max(r, Math.Max(g, b));
        var lo = Math.Min(r, Math.Min(g, b));
        if (hi <= 1 + eps && lo >= -eps) return;
        if (hi - lo <= eps * Math.Max(1, Math.Abs(hi)))
        {
            r = g = b = Math.Clamp(hi, 0, 1); // gray: plain clipping, exactly as before
            return;
        }

        ToOkLab(r, g, b, out var L, out var A, out var B);
        var c = Math.Sqrt(A * A + B * B);
        var lc = Math.Clamp(L, 0, 1);
        var anchor = lc + (0.5 - lc) * (c / (c + AnchorChroma));
        // The anchor is a gray inside the gamut, the color isn't: bisect along the line for the boundary.
        double inside = 0, outside = 1;
        for (var i = 0; i < 24; i++)
        {
            var s = (inside + outside) / 2;
            FromOkLab(anchor + (L - anchor) * s, A * s, B * s, out var tr, out var tg, out var tb);
            if (Math.Max(tr, Math.Max(tg, tb)) <= 1 + eps && Math.Min(tr, Math.Min(tg, tb)) >= -eps) inside = s;
            else outside = s;
        }
        FromOkLab(anchor + (L - anchor) * inside, A * inside, B * inside, out r, out g, out b);
    }

    /// <summary>Linear sRGB → OKLab (Björn Ottosson).</summary>
    static void ToOkLab(double r, double g, double b, out double L, out double A, out double B)
    {
        var l = Math.Cbrt(0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b);
        var m = Math.Cbrt(0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b);
        var s = Math.Cbrt(0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b);
        L = 0.2104542553 * l + 0.7936177850 * m - 0.0040720468 * s;
        A = 1.9779984951 * l - 2.4285922050 * m + 0.4505937099 * s;
        B = 0.0259040371 * l + 0.7827717662 * m - 0.8086757660 * s;
    }

    /// <summary>OKLab → linear sRGB.</summary>
    static void FromOkLab(double L, double A, double B, out double r, out double g, out double b)
    {
        var l = L + 0.3963377774 * A + 0.2158037573 * B;
        var m = L - 0.1055613458 * A - 0.0638541728 * B;
        var s = L - 0.0894841775 * A - 1.2914855480 * B;
        l *= l * l;
        m *= m * m;
        s *= s * s;
        r = 4.0767416621 * l - 3.3077115913 * m + 0.2309699292 * s;
        g = -1.2684380046 * l + 2.6097574011 * m - 0.3413193965 * s;
        b = -0.0041960863 * l - 0.7034186147 * m + 1.7076147010 * s;
    }

    static double SmoothStep(double e0, double e1, double x)
    {
        var t = Math.Clamp((x - e0) / (e1 - e0), 0, 1);
        return t * t * (3 - 2 * t);
    }

    /// <summary>sRGB transfer function, extended past 1 (exposure can go there before the tone curve).</summary>
    public static double Encode(double v) => v <= 0.0031308 ? 12.92 * v : 1.055 * Math.Pow(v, 1 / 2.4) - 0.055;

    public static double Decode(double v) => v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);

    /// <summary>Applies the LUT to interleaved 16-bit RGB, in place, with tetrahedral interpolation.</summary>
    public void Apply(ushort[] rgb)
    {
        var pixels = rgb.Length / 3;
        const int chunk = 1 << 16;
        Parallel.For(0, (pixels + chunk - 1) / chunk, c =>
        {
            var end = Math.Min(pixels, (c + 1) * chunk);
            for (var i = c * chunk; i < end; i++)
            {
                var k = i * 3;
                Lookup(rgb[k], rgb[k + 1], rgb[k + 2], out var r, out var g, out var b);
                rgb[k] = r;
                rgb[k + 1] = g;
                rgb[k + 2] = b;
            }
        });
    }

    /// <summary>One color through the LUT (also for tests): 16-bit in, 16-bit out.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Lookup(ushort ir, ushort ig, ushort ib, out ushort or, out ushort og, out ushort ob)
    {
        const float scale = (N - 1) / 65535f;
        float fr = ir * scale, fg = ig * scale, fb = ib * scale;
        int r0 = Math.Min((int)fr, N - 2), g0 = Math.Min((int)fg, N - 2), b0 = Math.Min((int)fb, N - 2);
        float dr = fr - r0, dg = fg - g0, db = fb - b0;
        var t = _table;
        var c000 = ((r0 * N + g0) * N + b0) * 3;
        const int sr = N * N * 3, sg = N * 3, sb = 3;
        var c111 = c000 + sr + sg + sb;

        // Tetrahedral: split the cube cell into six tetrahedra along its diagonal; weights from the
        // ordering of the fractional parts. Exact for a linear (identity) LUT, smooth on curves.
        int a, bq;
        float w0, w1, w2, w3;
        if (dr >= dg)
        {
            if (dg >= db) { a = c000 + sr; bq = a + sg; w0 = 1 - dr; w1 = dr - dg; w2 = dg - db; w3 = db; }
            else if (dr >= db) { a = c000 + sr; bq = a + sb; w0 = 1 - dr; w1 = dr - db; w2 = db - dg; w3 = dg; }
            else { a = c000 + sb; bq = a + sr; w0 = 1 - db; w1 = db - dr; w2 = dr - dg; w3 = dg; }
        }
        else
        {
            if (db >= dg) { a = c000 + sb; bq = a + sg; w0 = 1 - db; w1 = db - dg; w2 = dg - dr; w3 = dr; }
            else if (db >= dr) { a = c000 + sg; bq = a + sb; w0 = 1 - dg; w1 = dg - db; w2 = db - dr; w3 = dr; }
            else { a = c000 + sg; bq = a + sr; w0 = 1 - dg; w1 = dg - dr; w2 = dr - db; w3 = db; }
        }
        or = ToU16(w0 * t[c000] + w1 * t[a] + w2 * t[bq] + w3 * t[c111]);
        og = ToU16(w0 * t[c000 + 1] + w1 * t[a + 1] + w2 * t[bq + 1] + w3 * t[c111 + 1]);
        ob = ToU16(w0 * t[c000 + 2] + w1 * t[a + 2] + w2 * t[bq + 2] + w3 * t[c111 + 2]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static ushort ToU16(float v) => (ushort)Math.Clamp((int)(v * 65535f + 0.5f), 0, 65535);
}
