using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using OpenCvSharp;

namespace Yape.Host.Develop;

/// <summary>
/// A healed spot (docs/design.md §6, *Spot heal*): a speck, a dust spot or a flare dot, painted over with a patch
/// of the photo from nearby. Anchored to the photo itself, not the frame: the centre is a fraction of the upright
/// original's width and height, the radius and the source offset fractions of its long edge, in the original's
/// orientation — so turning, straightening and cropping never move a spot off its speck.
/// </summary>
public sealed record HealSpot
{
    /// <summary>A reef tank's water can hold a couple of thousand specks in one frame.</summary>
    public const int Max = 2000;

    public double X { get; init; }
    public double Y { get; init; }
    public double R { get; init; }
    /// <summary>Where the patch comes from, relative to the centre; null (both) = picked automatically when rendering.</summary>
    public double? Dx { get; init; }
    public double? Dy { get; init; }

    [JsonIgnore]
    public bool HasSource => Dx is not null && Dy is not null;

    public HealSpot Clamped()
    {
        static double C(double v, double lo, double hi) => double.IsFinite(v) ? Math.Round(Math.Clamp(v, lo, hi), 5) : lo;
        var source = Dx is { } dx && Dy is { } dy && double.IsFinite(dx) && double.IsFinite(dy) && Math.Abs(dx) + Math.Abs(dy) > 1e-6;
        return new HealSpot
        {
            X = C(X, 0, 1),
            Y = C(Y, 0, 1),
            R = C(R, 0.0005, 0.1),
            Dx = source ? C(Dx!.Value, -0.5, 0.5) : null,
            Dy = source ? C(Dy!.Value, -0.5, 0.5) : null,
        };
    }
}

/// <summary>
/// The way between the upright original (where heal spots live) and a render's pixels: quarter turns, then
/// straightening about the frame's centre, then the crop — Renderer.Geometry forwards, MaskField.ToOriginal
/// backwards. Pixel (x, y) of the render has its centre at (x, y); a vector turns with the photo.
/// </summary>
public sealed class HealFrame
{
    readonly double _fw, _fh, _ox, _oy, _cos, _sin;
    readonly int _rotate;

    public HealFrame(Recipe recipe, int w, int h)
    {
        var c = recipe.Crop ?? new CropRect(0, 0, 1, 1);
        _fw = w / c.W;
        _fh = h / c.H;
        _ox = c.X * _fw;
        _oy = c.Y * _fh;
        var a = recipe.Angle * Math.PI / 180;
        (_cos, _sin) = (Math.Cos(a), Math.Sin(a));
        _rotate = ((recipe.Rotate % 4) + 4) % 4;
    }

    /// <summary>Render px per unit of the original's long edge (turning and straightening keep it).</summary>
    public double Scale => Math.Max(_fw, _fh);

    public (double X, double Y) ToRender(double u, double v)
    {
        var (a, b) = _rotate switch
        {
            1 => (1 - v, u),
            2 => (1 - u, 1 - v),
            3 => (v, 1 - u),
            _ => (u, v),
        };
        double ax = a * _fw - _fw / 2, by = b * _fh - _fh / 2;
        return (_fw / 2 + ax * _cos - by * _sin - _ox - 0.5, _fh / 2 + ax * _sin + by * _cos - _oy - 0.5);
    }

    public (double U, double V) ToOriginal(double x, double y)
    {
        double dx = x + 0.5 + _ox - _fw / 2, dy = y + 0.5 + _oy - _fh / 2;
        var a = (_fw / 2 + dx * _cos + dy * _sin) / _fw;
        var b = (_fh / 2 - dx * _sin + dy * _cos) / _fh;
        return _rotate switch
        {
            1 => (b, 1 - a),
            2 => (1 - a, 1 - b),
            3 => (1 - b, a),
            _ => (a, b),
        };
    }

    /// <summary>A vector in long-edge units of the original → render px.</summary>
    public (double X, double Y) VectorToRender(double dx, double dy)
    {
        var (a, b) = _rotate switch
        {
            1 => (-dy, dx),
            2 => (-dx, -dy),
            3 => (dy, -dx),
            _ => (dx, dy),
        };
        a *= Scale;
        b *= Scale;
        return (a * _cos - b * _sin, a * _sin + b * _cos);
    }

    public (double Dx, double Dy) VectorToOriginal(double x, double y)
    {
        var a = (x * _cos + y * _sin) / Scale;
        var b = (-x * _sin + y * _cos) / Scale;
        return _rotate switch
        {
            1 => (b, -a),
            2 => (-a, -b),
            3 => (-b, a),
            _ => (a, b),
        };
    }
}

/// <summary>
/// Spot healing on a render's 16-bit pixels, before any color work (Renderer.Apply), so whatever the sliders do
/// afterwards treats the patch like the photo around it. Each spot copies a patch from its source (a whole-pixel
/// offset, so the noise there comes along unsmoothed — on a dark, noisy background a smoothed patch shows), shifted
/// by the difference between the two surroundings (per channel, a plane through eight sectors' medians: robust to
/// another speck in the ring, follows a gradient), and blends it in with a soft edge: full inside half the radius,
/// none at the radius.
/// </summary>
public static class Heal
{
    /// <summary>Where the full patch ends, as a fraction of the radius; out to the radius it fades.</summary>
    public const double Core = 0.5;
    /// <summary>The ring just outside the spot that the patch is matched to.</summary>
    const double RingOut = 1.35;

    public readonly record struct Spot(double X, double Y, double R);

    /// <summary>Heals the recipe's spots into `data` (w×h, interleaved RGB), in place.</summary>
    public static void Apply(ushort[] data, int w, int h, Recipe recipe)
    {
        if (recipe.Heal is not { Length: > 0 } spots) return;
        var frame = new HealFrame(recipe, w, h);
        var placed = spots.Select(s =>
        {
            var (x, y) = frame.ToRender(s.X, s.Y);
            return new Spot(x, y, Math.Max(0.75, s.R * frame.Scale));
        }).ToArray();
        for (var i = 0; i < spots.Length; i++)
        {
            var p = placed[i];
            // Off this render (cropped away): nothing to do.
            if (p.X + p.R * RingOut < 0 || p.Y + p.R * RingOut < 0 || p.X - p.R * RingOut > w - 1 || p.Y - p.R * RingOut > h - 1) continue;
            var (ox, oy) = spots[i].HasSource
                ? frame.VectorToRender(spots[i].Dx!.Value, spots[i].Dy!.Value)
                : PickSource(data, w, h, p, placed.Where((_, j) => j != i));
            Blend(data, w, h, p, (int)Math.Round(ox), (int)Math.Round(oy));
        }
    }

    /// <summary>The spots without a source get one, picked on these pixels (a render with the recipe's geometry).</summary>
    public static HealSpot[] Resolve(Pixels px, Recipe recipe, IReadOnlyList<HealSpot> spots, IReadOnlyList<HealSpot>? others = null)
    {
        var frame = new HealFrame(recipe, px.Width, px.Height);
        Spot Place(HealSpot s)
        {
            var (x, y) = frame.ToRender(s.X, s.Y);
            return new Spot(x, y, Math.Max(0.75, s.R * frame.Scale));
        }
        var all = spots.Concat(others ?? []).Select(Place).ToArray();
        // Each pick only reads the pixels: in parallel (a couple of thousand proposals take ~1 ms each).
        return spots.AsParallel().AsOrdered().Select((s, i) =>
        {
            if (s.HasSource) return s;
            var (ox, oy) = PickSource(px.Data, px.Width, px.Height, all[i], all.Where((_, j) => j != i));
            var (dx, dy) = frame.VectorToOriginal(Math.Round(ox), Math.Round(oy));
            return (s with { Dx = dx, Dy = dy }).Clamped();
        }).ToArray();
    }

    /// <summary>
    /// A nearby patch to copy from (an offset in render px): 48 candidates, 2.6–4.5 radii away in 16 directions,
    /// inside the photo and clear of the other spots; the one whose surroundings match the spot's best (texture
    /// after the brightness shift, then the shift itself), whose inside holds no speck of its own, and nearer wins
    /// ties. Sampled at points scaled with the radius, so a preview and an export choose alike.
    /// </summary>
    public static (double X, double Y) PickSource(ushort[] data, int w, int h, Spot spot, IEnumerable<Spot> avoid)
    {
        var others = avoid.ToArray();
        var r = spot.R;
        // The spot's own surroundings: their spread is the noise a candidate is measured against.
        var ring = RingPoints(r);
        var inner = InnerPoints(r);
        var dst = new float[ring.Length * 3];
        for (var k = 0; k < ring.Length; k++) Sample(data, w, h, spot.X + ring[k].X, spot.Y + ring[k].Y, dst, k * 3);
        var noise = Spread(dst, ring.Length);

        (double X, double Y) best = (r * 2.6, 0);
        var bestCost = double.MaxValue;
        var src = new float[ring.Length * 3];
        var ins = new float[inner.Length * 3];
        foreach (var dist in (ReadOnlySpan<double>)[2.6, 3.4, 4.5])
            for (var a = 0; a < 16; a++)
            {
                var t = a * Math.PI / 8;
                var d = Math.Max(dist * r, r * RingOut + r + 2);
                var ox = Math.Round(d * Math.Cos(t));
                var oy = Math.Round(d * Math.Sin(t));
                double sx = spot.X + ox, sy = spot.Y + oy;
                var reach = r * RingOut;
                if (sx - reach < 0 || sy - reach < 0 || sx + reach > w - 1 || sy + reach > h - 1) continue;
                if (others.Any(o => Math.Pow(o.X - sx, 2) + Math.Pow(o.Y - sy, 2) < Math.Pow(o.R + r, 2))) continue;

                for (var k = 0; k < ring.Length; k++) Sample(data, w, h, sx + ring[k].X, sy + ring[k].Y, src, k * 3);
                for (var k = 0; k < inner.Length; k++) Sample(data, w, h, sx + inner[k].X, sy + inner[k].Y, ins, k * 3);
                // Mean shift per channel, then what's left: texture mismatch.
                double texture = 0, shift = 0;
                for (var c = 0; c < 3; c++)
                {
                    double mean = 0;
                    for (var k = 0; k < ring.Length; k++) mean += dst[k * 3 + c] - src[k * 3 + c];
                    mean /= ring.Length;
                    shift += mean * mean;
                    for (var k = 0; k < ring.Length; k++)
                    {
                        var e = dst[k * 3 + c] - src[k * 3 + c] - mean;
                        texture += e * e;
                    }
                }
                texture /= ring.Length;
                // A speck inside the patch: points far from the patch's own surroundings.
                var lumRing = Luma(src, ring.Length);
                Array.Sort(lumRing);
                var median = lumRing[lumRing.Length / 2];
                double speck = 0;
                for (var k = 0; k < inner.Length; k++)
                {
                    var dev = Math.Abs(0.2126 * ins[k * 3] + 0.7152 * ins[k * 3 + 1] + 0.0722 * ins[k * 3 + 2] - median);
                    speck = Math.Max(speck, dev - 3 * noise);
                }
                var cost = texture + 0.5 * shift + 8 * Math.Max(0, speck) * Math.Max(0, speck) + 0.05 * noise * noise * dist;
                if (cost < bestCost)
                {
                    bestCost = cost;
                    best = (ox, oy);
                }
            }
        return best;
    }

    /// <summary>The patch, shifted to its new surroundings, blended in.</summary>
    static void Blend(ushort[] data, int w, int h, Spot s, int ox, int oy)
    {
        var r = s.R;
        var reach = (int)Math.Ceiling(r * RingOut) + 1;
        int x0 = Math.Max(0, (int)Math.Floor(s.X) - reach), x1 = Math.Min(w - 1, (int)Math.Ceiling(s.X) + reach);
        int y0 = Math.Max(0, (int)Math.Floor(s.Y) - reach), y1 = Math.Min(h - 1, (int)Math.Ceiling(s.Y) + reach);
        if (x0 > x1 || y0 > y1) return;

        // The surroundings' difference (spot − source), per channel and sector of the ring.
        var sectors = new List<float>[8 * 3];
        for (var i = 0; i < sectors.Length; i++) sectors[i] = [];
        for (var y = y0; y <= y1; y++)
            for (var x = x0; x <= x1; x++)
            {
                double dx = x - s.X, dy = y - s.Y;
                var d = Math.Sqrt(dx * dx + dy * dy) / r;
                if (d < 1 || d > RingOut) continue;
                var sector = (int)((Math.Atan2(dy, dx) + Math.PI) / (2 * Math.PI) * 8) & 7;
                var i = (y * w + x) * 3;
                var j = (Math.Clamp(y + oy, 0, h - 1) * w + Math.Clamp(x + ox, 0, w - 1)) * 3;
                for (var c = 0; c < 3; c++) sectors[sector * 3 + c].Add(data[i + c] - data[j + c]);
            }
        // A plane per channel through the sectors' medians: a + b·dx/r + c·dy/r (centre a; b, c the gradient).
        var plane = new double[3, 3];
        for (var c = 0; c < 3; c++)
        {
            var all = Enumerable.Range(0, 8).SelectMany(k => sectors[k * 3 + c]).ToList();
            if (all.Count == 0) continue;
            var fallback = Median(all);
            double sum = 0, gx = 0, gy = 0;
            int filled = 0;
            for (var k = 0; k < 8; k++)
            {
                var m = sectors[k * 3 + c].Count > 0 ? Median(sectors[k * 3 + c]) : fallback;
                if (sectors[k * 3 + c].Count > 0) filled++;
                // Sector k's middle direction, at the ring's middle radius.
                var t = (k + 0.5) * Math.PI / 4 - Math.PI;
                sum += m;
                gx += m * Math.Cos(t);
                gy += m * Math.Sin(t);
            }
            plane[c, 0] = sum / 8;
            // A gradient needs the ring all round (a spot at the edge gets the constant shift only).
            if (filled == 8)
            {
                var rho = (1 + RingOut) / 2;
                plane[c, 1] = gx / 4 / rho;
                plane[c, 2] = gy / 4 / rho;
            }
        }

        // The patch first (source and spot may overlap), then blended in.
        var bw = x1 - x0 + 1;
        var patch = new float[(y1 - y0 + 1) * bw * 3];
        for (var y = y0; y <= y1; y++)
            for (var x = x0; x <= x1; x++)
            {
                var j = (Math.Clamp(y + oy, 0, h - 1) * w + Math.Clamp(x + ox, 0, w - 1)) * 3;
                var p = ((y - y0) * bw + (x - x0)) * 3;
                double nx = (x - s.X) / r, ny = (y - s.Y) / r;
                for (var c = 0; c < 3; c++) patch[p + c] = (float)(data[j + c] + plane[c, 0] + plane[c, 1] * nx + plane[c, 2] * ny);
            }
        for (var y = y0; y <= y1; y++)
            for (var x = x0; x <= x1; x++)
            {
                double dx = x - s.X, dy = y - s.Y;
                var d = Math.Sqrt(dx * dx + dy * dy) / r;
                if (d >= 1) continue;
                var t = Math.Clamp((d - Core) / (1 - Core), 0, 1);
                var a = (float)(1 - t * t * (3 - 2 * t));
                var i = (y * w + x) * 3;
                var p = ((y - y0) * bw + (x - x0)) * 3;
                for (var c = 0; c < 3; c++)
                    data[i + c] = (ushort)Math.Clamp((int)(data[i + c] + a * (patch[p + c] - data[i + c]) + 0.5f), 0, 65535);
            }
    }

    static (double X, double Y)[] RingPoints(double r) =>
        [.. from k in Enumerable.Range(0, 2) from a in Enumerable.Range(0, 16)
            let rho = r * (1.08 + 0.2 * k)
            let t = (a + 0.5 * k) * Math.PI / 8
            select (rho * Math.Cos(t), rho * Math.Sin(t))];

    static (double X, double Y)[] InnerPoints(double r) =>
        [(0, 0), .. from k in Enumerable.Range(1, 3) from a in Enumerable.Range(0, 8)
            let rho = r * 0.3 * k
            let t = (a + 0.5 * (k % 2)) * Math.PI / 4
            select (rho * Math.Cos(t), rho * Math.Sin(t))];

    /// <summary>The pixel nearest (x, y), clamped to the image.</summary>
    static void Sample(ushort[] data, int w, int h, double x, double y, float[] to, int at)
    {
        var i = (Math.Clamp((int)Math.Round(y), 0, h - 1) * w + Math.Clamp((int)Math.Round(x), 0, w - 1)) * 3;
        to[at] = data[i];
        to[at + 1] = data[i + 1];
        to[at + 2] = data[i + 2];
    }

    static float[] Luma(float[] rgb, int n)
    {
        var l = new float[n];
        for (var k = 0; k < n; k++) l[k] = (float)(0.2126 * rgb[k * 3] + 0.7152 * rgb[k * 3 + 1] + 0.0722 * rgb[k * 3 + 2]);
        return l;
    }

    /// <summary>A robust spread of the luminance (MAD as a sigma), at least a little, so a flat test image isn't fussy.</summary>
    static double Spread(float[] rgb, int n)
    {
        var l = Luma(rgb, n);
        Array.Sort(l);
        var median = l[n / 2];
        var dev = l.Select(v => Math.Abs(v - median)).OrderBy(v => v).ToArray();
        return Math.Max(64, 1.4826 * dev[n / 2]);
    }

    static double Median(List<float> v)
    {
        v.Sort();
        return v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2.0;
    }

    // --- Finding specks --------------------------------------------------------------------------------------

    /// <summary>
    /// Small bright isolated blobs on a dark background — particles floating in aquarium water, sensor dust against a
    /// night sky, flare dots — proposed as spots (render px), most obvious first. A white top-hat (the photo minus its
    /// morphological opening, ~1.2 % of the long edge) keeps what's bright and smaller than that; above a threshold of
    /// the noise (sensitivity 0–100 lowers it) and where the opened background is dark. Each blob must be roundish and
    /// alone: its surrounding ring dark and quiet, so a fish's patterns, an eye's catchlight and a bright edge don't
    /// count. The radius covers the blob down to a third of the threshold (out-of-focus particles are soft discs).
    /// </summary>
    public static List<Spot> FindSpecks(Pixels px, double sensitivity, int limit = 300)
    {
        var (w, h) = (px.Width, px.Height);
        var d = px.Data;
        var l = new float[w * h];
        Parallel.For(0, h, y =>
        {
            for (var x = 0; x < w; x++)
            {
                var i = (y * w + x) * 3;
                l[y * w + x] = (0.2126f * d[i] + 0.7152f * d[i + 1] + 0.0722f * d[i + 2]) / 65535f;
            }
        });
        using var luma = new Mat(h, w, MatType.CV_32FC1);
        Marshal.Copy(l, 0, luma.Data, l.Length);
        using var smooth = new Mat();
        Cv2.GaussianBlur(luma, smooth, new OpenCvSharp.Size(0, 0), 0.8);
        // The noise: a robust spread of what a small blur takes away (scaled to the smoothed image's).
        using var blurred = new Mat();
        Cv2.GaussianBlur(luma, blurred, new OpenCvSharp.Size(0, 0), 2);
        using var hp = new Mat();
        Cv2.Absdiff(luma, blurred, hp);
        var noise = Math.Max(0.002, 1.4826 * SampledMedian(Floats(hp)) / 1.6);

        var k = Math.Max(15, (int)(Math.Max(w, h) * 0.012) | 1);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new OpenCvSharp.Size(k, k));
        using var opened = new Mat();
        Cv2.MorphologyEx(smooth, opened, MorphTypes.Open, kernel);
        using var tophatMat = new Mat();
        Cv2.Subtract(smooth, opened, tophatMat);
        var sm = Floats(smooth);
        var background = Floats(opened);
        var tophat = Floats(tophatMat);

        var s = Math.Clamp(sensitivity, 0, 100) / 100;
        var threshold = (float)(noise * (12 - 8 * s) + 0.03 * (1 - s));
        using var strong = new Mat(h, w, MatType.CV_8UC1);
        using var weak = new Mat(h, w, MatType.CV_8UC1);
        var bytes = new byte[w * h];
        for (var i = 0; i < bytes.Length; i++) bytes[i] = tophat[i] > threshold ? (byte)255 : (byte)0;
        Marshal.Copy(bytes, 0, strong.Data, bytes.Length);
        for (var i = 0; i < bytes.Length; i++) bytes[i] = tophat[i] > threshold / 3 ? (byte)255 : (byte)0;
        Marshal.Copy(bytes, 0, weak.Data, bytes.Length);

        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        var n = Cv2.ConnectedComponentsWithStats(strong, labels, stats, centroids, PixelConnectivity.Connectivity8);
        using var weakLabels = new Mat();
        using var weakStats = new Mat();
        using var weakCentroids = new Mat();
        Cv2.ConnectedComponentsWithStats(weak, weakLabels, weakStats, weakCentroids, PixelConnectivity.Connectivity8);
        var wl = new int[w * h];
        Marshal.Copy(weakLabels.Data, wl, 0, wl.Length);

        var found = new List<(Spot Spot, double Score)>();
        var maxSide = k * 0.8;
        for (var i = 1; i < n; i++)
        {
            var area = stats.At<int>(i, (int)ConnectedComponentsTypes.Area);
            int bw = stats.At<int>(i, (int)ConnectedComponentsTypes.Width), bh = stats.At<int>(i, (int)ConnectedComponentsTypes.Height);
            if (area < 2 || bw > maxSide || bh > maxSide) continue;
            if (Math.Max(bw, bh) > 3 * Math.Min(bw, bh) || area < 0.3 * bw * bh) continue;
            double cx = centroids.At<double>(i, 0), cy = centroids.At<double>(i, 1);
            int ix = Math.Clamp((int)Math.Round(cx), 0, w - 1), iy = Math.Clamp((int)Math.Round(cy), 0, h - 1);
            var bg = background[iy * w + ix];
            if (bg > 0.45) continue;

            // The blob's extent down to the weak threshold.
            var label = wl[iy * w + ix];
            double ext = Math.Max(bw, bh) / 2.0;
            if (label > 0)
            {
                int ww = weakStats.At<int>(label, (int)ConnectedComponentsTypes.Width), wh = weakStats.At<int>(label, (int)ConnectedComponentsTypes.Height);
                if (Math.Max(ww, wh) <= k * 1.2) ext = Math.Max(ext, Math.Max(ww, wh) / 2.0);
            }
            var r = ext * 1.35 + 1.5;

            // Alone in the dark: the ring around it as dark as the background at its centre, and as quiet as water —
            // the dark parts of a fish have fine bright detail too, but its surroundings are textured.
            int bright = 0, total = 0;
            var ring = new List<float>(48);
            for (var a = 0; a < 24; a++)
                for (var j = 0; j < 2; j++)
                {
                    var t = a * Math.PI / 12;
                    var rho = r * (1.4 + 0.5 * j) + 1;
                    int x = (int)Math.Round(cx + rho * Math.Cos(t)), y = (int)Math.Round(cy + rho * Math.Sin(t));
                    if (x < 0 || y < 0 || x >= w || y >= h) continue;
                    total++;
                    ring.Add(sm[y * w + x]);
                    if (sm[y * w + x] - bg > threshold) bright++;
                }
            if (total < 24 || bright > total / 8) continue;
            ring.Sort();
            var median = ring[ring.Count / 2];
            var spread = 1.4826 * ring.Select(v => Math.Abs(v - median)).Order().ElementAt(ring.Count / 2);
            if (spread > MaxRingSpread * noise) continue;
            float peak = 0;
            for (var y = Math.Max(0, iy - 1); y <= Math.Min(h - 1, iy + 1); y++)
                for (var x = Math.Max(0, ix - 1); x <= Math.Min(w - 1, ix + 1); x++)
                    peak = Math.Max(peak, tophat[y * w + x]);
            found.Add((new Spot(cx, cy, r), peak / noise));
        }
        return found.OrderByDescending(f => f.Score).Take(limit).Select(f => f.Spot).ToList();
    }

    /// <summary>How textured a speck's surroundings may be, in units of the noise.</summary>
    public static double MaxRingSpread = 2.5;

    static float[] Floats(Mat m)
    {
        var a = new float[m.Rows * m.Cols];
        Marshal.Copy(m.Data, a, 0, a.Length);
        return a;
    }

    static double SampledMedian(float[] v)
    {
        var step = Math.Max(1, v.Length / 200_000);
        var sample = new List<float>(v.Length / step + 1);
        for (var i = 0; i < v.Length; i += step) sample.Add(v[i]);
        sample.Sort();
        return sample.Count > 0 ? sample[sample.Count / 2] : 0;
    }

    /// <summary>
    /// Proposals for the recipe: specks found on a render with the recipe's geometry (the proxy), minus those an
    /// existing spot already covers, each with its source picked — so the user sees exactly what accepting gives.
    /// </summary>
    public static HealSpot[] Propose(Pixels px, Recipe recipe, double sensitivity)
    {
        var frame = new HealFrame(recipe, px.Width, px.Height);
        var existing = (recipe.Heal ?? []).Select(s =>
        {
            var (x, y) = frame.ToRender(s.X, s.Y);
            return new Spot(x, y, s.R * frame.Scale);
        }).ToArray();
        var specks = FindSpecks(px, sensitivity, Math.Max(0, HealSpot.Max - existing.Length))
            .Where(p => !existing.Any(e => Math.Pow(e.X - p.X, 2) + Math.Pow(e.Y - p.Y, 2) < Math.Pow(e.R, 2)))
            .ToList();
        var spots = specks.Select(p =>
        {
            var (u, v) = frame.ToOriginal(p.X, p.Y);
            return new HealSpot { X = u, Y = v, R = p.R / frame.Scale }.Clamped();
        }).ToList();
        return Resolve(px, recipe, spots, recipe.Heal);
    }
}
