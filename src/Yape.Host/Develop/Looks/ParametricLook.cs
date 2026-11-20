namespace Yape.Host.Develop.Looks;

/// <summary>A hue range to nudge, in OKLCh degrees: hue shift and chroma scale fade out toward the edges.</summary>
public sealed record HueBand(double Center, double Width, double Shift = 0, double Saturation = 1);

/// <summary>Toning: a tint added to the shadows or highlights (OKLab hue in degrees, strength in chroma units).</summary>
public sealed record Tone(double Hue, double Amount);

/// <summary>
/// A look built from a few photographic moves rather than a borrowed LUT (docs/design.md §12a: ours to ship
/// under MIT): optional black-and-white channel mix, tone curves (master and per channel — where film looks
/// get their color crossovers), overall saturation, hue-band nudges and split toning in OKLab.
/// </summary>
public sealed class ParametricLook : ILook
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Group { get; init; } = "Color";
    public string? Description { get; init; }

    /// <summary>B&amp;W: weights of R, G, B (linear light) for the gray value — the "color filter".</summary>
    public (double R, double G, double B)? Mono { get; init; }
    public Curve Master { get; init; } = Curve.Identity;
    public Curve? Red { get; init; }
    public Curve? Green { get; init; }
    public Curve? Blue { get; init; }
    public double Saturation { get; init; } = 1;
    public HueBand[] Bands { get; init; } = [];
    public Tone? Shadows { get; init; }
    public Tone? Highlights { get; init; }

    public void Apply(ref double r, ref double g, ref double b)
    {
        if (Mono is var (wr, wg, wb))
        {
            var y = ColorLut.Encode(Math.Clamp(wr * ColorLut.Decode(r) + wg * ColorLut.Decode(g) + wb * ColorLut.Decode(b), 0, 1));
            r = g = b = y;
        }

        r = Master[r];
        g = Master[g];
        b = Master[b];
        if (Red is not null) r = Red[r];
        if (Green is not null) g = Green[g];
        if (Blue is not null) b = Blue[b];

        if (Saturation == 1 && Bands.Length == 0 && Shadows is null && Highlights is null) return;

        var (L, A, B) = Oklab.FromLinear(ColorLut.Decode(r), ColorLut.Decode(g), ColorLut.Decode(b));
        var c = Math.Sqrt(A * A + B * B) * Saturation;
        var h = Math.Atan2(B, A) * 180 / Math.PI;
        foreach (var band in Bands)
        {
            var dh = Math.Abs(((h - band.Center) % 360 + 540) % 360 - 180);
            if (dh >= band.Width) continue;
            // A cosine falloff: full effect at the center, none at the edge — no visible seams between hues.
            var w = 0.5 + 0.5 * Math.Cos(Math.PI * dh / band.Width);
            // Weighted by chroma too: grays and near-grays have no hue to nudge.
            var cw = w * Math.Min(1, c / 0.04);
            h += band.Shift * cw;
            c *= 1 + (band.Saturation - 1) * cw;
        }
        A = c * Math.Cos(h * Math.PI / 180);
        B = c * Math.Sin(h * Math.PI / 180);
        if (Shadows is { } sh)
        {
            var w = Math.Pow(Math.Clamp((0.55 - L) / 0.55, 0, 1), 1.5);
            A += sh.Amount * w * Math.Cos(sh.Hue * Math.PI / 180);
            B += sh.Amount * w * Math.Sin(sh.Hue * Math.PI / 180);
        }
        if (Highlights is { } hl)
        {
            var w = Math.Pow(Math.Clamp((L - 0.45) / 0.55, 0, 1), 1.5);
            A += hl.Amount * w * Math.Cos(hl.Hue * Math.PI / 180);
            B += hl.Amount * w * Math.Sin(hl.Hue * Math.PI / 180);
        }
        var (lr, lg, lb) = Oklab.ToLinear(L, A, B);
        r = ColorLut.Encode(Math.Clamp(lr, 0, 1));
        g = ColorLut.Encode(Math.Clamp(lg, 0, 1));
        b = ColorLut.Encode(Math.Clamp(lb, 0, 1));
    }
}
