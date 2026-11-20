namespace Yape.Host.Develop.Looks;

/// <summary>
/// A look (docs/design.md §6 "Profile / film simulation"): a styling step on display-referred values —
/// sRGB-encoded, 0…1 in, 0…1 out. It runs inside the color LUT after white balance and exposure (which
/// correct the photo) and before the tone and color sliders (which fine-tune on top), so it costs nothing
/// per pixel. The recipe's Look Amount blends it with what went in.
/// </summary>
public interface ILook
{
    /// <summary>Stable id stored in recipes: "neg-natural", "cube:My Fuji.cube".</summary>
    string Id { get; }
    string Name { get; }
    /// <summary>Color, B&amp;W or Imported: the picker's tabs.</summary>
    string Group { get; }
    string? Description { get; }

    void Apply(ref double r, ref double g, ref double b);
}

/// <summary>Color math shared by the LUT and the looks.</summary>
public static class Oklab
{
    /// <summary>linear sRGB → OKLab (Björn Ottosson).</summary>
    public static (double L, double A, double B) FromLinear(double r, double g, double b)
    {
        var l = Math.Cbrt(0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b);
        var m = Math.Cbrt(0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b);
        var s = Math.Cbrt(0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b);
        return (0.2104542553 * l + 0.7936177850 * m - 0.0040720468 * s,
            1.9779984951 * l - 2.4285922050 * m + 0.4505937099 * s,
            0.0259040371 * l + 0.7827717662 * m - 0.8086757660 * s);
    }

    public static (double R, double G, double B) ToLinear(double L, double A, double B)
    {
        var l = L + 0.3963377774 * A + 0.2158037573 * B;
        var m = L - 0.1055613458 * A - 0.0638541728 * B;
        var s = L - 0.0894841775 * A - 1.2914855480 * B;
        l *= l * l;
        m *= m * m;
        s *= s * s;
        return (4.0767416621 * l - 3.3077115913 * m + 0.2309699292 * s,
            -1.2684380046 * l + 2.6097574011 * m - 0.3413193965 * s,
            -0.0041960863 * l - 0.7034186147 * m + 1.7076147010 * s);
    }
}

/// <summary>
/// A monotone curve through control points (Fritsch–Carlson cubic: no overshoot, so a curve never turns
/// back on itself and inverts tones), sampled into a table for speed.
/// </summary>
public sealed class Curve
{
    const int Steps = 1024;
    readonly double[] _table = new double[Steps + 1];

    public static readonly Curve Identity = new((0, 0), (1, 1));

    public Curve(params (double X, double Y)[] points)
    {
        var p = points.OrderBy(q => q.X).ToArray();
        var n = p.Length;
        var d = new double[n - 1];
        for (var i = 0; i < n - 1; i++) d[i] = (p[i + 1].Y - p[i].Y) / (p[i + 1].X - p[i].X);
        var m = new double[n];
        m[0] = d[0];
        m[n - 1] = d[n - 2];
        for (var i = 1; i < n - 1; i++) m[i] = d[i - 1] * d[i] <= 0 ? 0 : (d[i - 1] + d[i]) / 2;
        for (var i = 0; i < n - 1; i++)
        {
            if (d[i] == 0)
            {
                m[i] = m[i + 1] = 0;
                continue;
            }
            var a = m[i] / d[i];
            var b = m[i + 1] / d[i];
            var h = a * a + b * b;
            if (h > 9)
            {
                var t = 3 / Math.Sqrt(h);
                m[i] = t * a * d[i];
                m[i + 1] = t * b * d[i];
            }
        }
        for (var k = 0; k <= Steps; k++)
        {
            var x = (double)k / Steps;
            var i = 0;
            while (i < n - 2 && x > p[i + 1].X) i++;
            if (x <= p[0].X)
            {
                _table[k] = p[0].Y;
                continue;
            }
            if (x >= p[n - 1].X)
            {
                _table[k] = p[n - 1].Y;
                continue;
            }
            var hgt = p[i + 1].X - p[i].X;
            var t = (x - p[i].X) / hgt;
            var t2 = t * t;
            var t3 = t2 * t;
            _table[k] = (2 * t3 - 3 * t2 + 1) * p[i].Y + (t3 - 2 * t2 + t) * hgt * m[i]
                + (-2 * t3 + 3 * t2) * p[i + 1].Y + (t3 - t2) * hgt * m[i + 1];
        }
    }

    public double this[double x]
    {
        get
        {
            var f = Math.Clamp(x, 0, 1) * Steps;
            var i = Math.Min((int)f, Steps - 1);
            return _table[i] + (_table[i + 1] - _table[i]) * (f - i);
        }
    }
}
