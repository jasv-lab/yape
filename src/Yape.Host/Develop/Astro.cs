using NetVips;
using OpenCvSharp;
using Yape.Host.Culling;
using Yape.Host.Library;

namespace Yape.Host.Develop;

/// <summary>
/// Night-sky stacking (docs/design.md §7, *Astro*): many frames from a tripod merged into one with far less noise.
/// The sky turns between frames, so it's aligned on its stars — detected as bright points over the local
/// background, matched frame to frame (a coarse shift that most star pairings vote for, then nearest-star pairs and
/// a robust rotation + shift fit) — while the ground, which doesn't move on a tripod, is stacked as it is; the sky mask (the AI one) says
/// which is which. Without a ground ("sky only"), everything follows the stars.
///
/// The merge is a sigma-clipped mean: per pixel, values more than 2.5 σ from that pixel's mean over the frames are
/// dropped — a satellite, a plane, a hot pixel in one frame — and the rest averaged. Two passes over the frames (mean
/// and spread, then the clipped mean), each frame loaded and warped once per pass, so 50 frames don't need 50 frames
/// of memory.
/// </summary>
public static class Astro
{
    public const string Sky = "astro", SkyAndGround = "astro-ground";
    const double Kappa = 2.5;
    const int MaxStars = 300;

    /// <summary>Stacks the files in `folder`. `skyMask` (0…1 over the upright frame) is needed for SkyAndGround.</summary>
    public static StitchResult Stack(IReadOnlyList<PhotoFile> files, string mode, string folder, Func<int, int, float>? skyMask)
    {
        if (files.Count < 3) throw new Stacking.StackException("Stacking a night sky needs at least three frames (ten or more is better).");
        if (mode == SkyAndGround && skyMask is null)
            throw new Stacking.StackException("Telling sky from ground needs the sky model. Add a Sky mask to one photo once (yape asks before downloading it), or stack \"sky only\".");
        var reference = files.Count / 2;
        var refPx = Renderer.Load(files[reference].Path, 0);
        var (w, h) = (refPx.Width, refPx.Height);

        // Where stars may be looked for: the sky, a little in from its edge.
        var skyAt = new float[w * h];
        Parallel.For(0, h, y =>
        {
            for (var x = 0; x < w; x++) skyAt[y * w + x] = mode == SkyAndGround ? skyMask!(x, y) : 1;
        });
        var refStars = Stars(refPx, skyAt);
        if (refStars.Count < 8)
            throw new Stacking.StackException("Couldn't find enough stars in the middle frame to line the sky up on. Is it a night sky, in focus?");

        // Each frame's transform onto the reference (2×3 affine; identity for the reference).
        var transforms = new double[files.Count][];
        for (var i = 0; i < files.Count; i++)
        {
            if (i == reference)
            {
                transforms[i] = [1, 0, 0, 0, 1, 0];
                continue;
            }
            var px = Renderer.Load(files[i].Path, 0);
            if (px.Width != w || px.Height != h) throw new Stacking.StackException("These photos aren't the same size, so they're not one series.");
            transforms[i] = AlignStars(Stars(px, skyAt), refStars)
                ?? throw new Stacking.StackException($"The stars in {Path.GetFileName(files[i].Path)} couldn't be matched to the others." +
                   (mode == Sky ? " If there's ground in the frames, stack \"sky + ground\": its detail looks like stars that don't move." : ""));
        }

        var identity = new double[] { 1, 0, 0, 0, 1, 0 };
        var sky = ClippedMean(files, transforms, w, h);
        var ground = mode == SkyAndGround ? ClippedMean(files, files.Select(_ => identity).ToArray(), w, h) : null;

        var result = new ushort[w * h * 3];
        Parallel.For(0, h, y =>
        {
            for (var x = 0; x < w; x++)
            {
                var i = y * w + x;
                var a = ground is null ? 1 : skyAt[i];
                for (var c = 0; c < 3; c++)
                {
                    var v = sky[i * 3 + c] * a + (ground is null ? 0 : ground[i * 3 + c] * (1 - a));
                    result[i * 3 + c] = (ushort)Math.Clamp(v + 0.5f, 0, 65535);
                }
            }
        });

        var stem = $"{Path.GetFileNameWithoutExtension(files[0].Path)}-{Path.GetFileNameWithoutExtension(files[^1].Path)} stacked";
        Directory.CreateDirectory(folder);
        var path = Stitching.FreeName(folder, stem, ".tif");
        using (var img = Image.NewFromMemory(result, w, h, 3, Enums.BandFormat.Ushort))
        using (var typed = img.Copy(interpretation: Enums.Interpretation.Rgb16))
        using (var tagged = Exporter.WithMetadata(typed, files[reference].Path, gps: true))
        {
            var part = path + ".part";
            tagged.Tiffsave(part, compression: Enums.ForeignTiffCompression.Deflate, predictor: Enums.ForeignTiffPredictor.Horizontal);
            File.Move(part, path);
        }
        return new StitchResult(path, w, h, null);
    }

    /// <summary>
    /// Stars: local maxima well above the local background (the photo minus a wide blur), on the sky only, refined to
    /// their brightness-weighted centers; the brightest few hundred.
    /// </summary>
    public static List<(float X, float Y, float Flux)> Stars(Pixels px, float[] sky)
    {
        var (w, h) = (px.Width, px.Height);
        using var gray = new Mat(h, w, MatType.CV_32FC1);
        var g = new float[w * h];
        for (var i = 0; i < g.Length; i++)
            g[i] = (px.Data[i * 3] * 0.2126f + px.Data[i * 3 + 1] * 0.7152f + px.Data[i * 3 + 2] * 0.0722f) / 65535f;
        System.Runtime.InteropServices.Marshal.Copy(g, 0, gray.Data, g.Length);
        using var bg = new Mat();
        Cv2.GaussianBlur(gray, bg, new OpenCvSharp.Size(0, 0), 12);
        using var detail = new Mat();
        Cv2.Subtract(gray, bg, detail);
        var d = new float[w * h];
        System.Runtime.InteropServices.Marshal.Copy(detail.Data, d, 0, d.Length);

        // Threshold from a robust spread of the sky's detail (median absolute deviation), so noise isn't a star.
        var sample = new List<float>();
        for (var i = 0; i < d.Length; i += 17) if (sky[i] > 0.5f) sample.Add(d[i]);
        if (sample.Count < 100) return [];
        sample.Sort();
        var median = sample[sample.Count / 2];
        var mad = sample.Select(v => Math.Abs(v - median)).OrderBy(v => v).ElementAt(sample.Count / 2);
        var threshold = median + 8 * Math.Max(mad * 1.4826f, 1e-4f);

        var stars = new List<(float, float, float)>();
        const int r = 3;
        for (var y = r; y < h - r; y++)
            for (var x = r; x < w - r; x++)
            {
                var v = d[y * w + x];
                if (v < threshold || sky[y * w + x] < 0.9f) continue;
                var isMax = true;
                for (var dy = -r; dy <= r && isMax; dy++)
                    for (var dx = -r; dx <= r; dx++)
                        if ((dx != 0 || dy != 0) && d[(y + dy) * w + x + dx] > v) { isMax = false; break; }
                if (!isMax) continue;
                float sx = 0, sy = 0, sf = 0;
                for (var dy = -2; dy <= 2; dy++)
                    for (var dx = -2; dx <= 2; dx++)
                    {
                        var f = Math.Max(0, d[(y + dy) * w + x + dx]);
                        sx += (x + dx) * f;
                        sy += (y + dy) * f;
                        sf += f;
                    }
                if (sf > 0) stars.Add((sx / sf, sy / sf, sf));
            }
        return stars.OrderByDescending(s => s.Item3).Take(MaxStars).ToList();
    }

    /// <summary>
    /// The rotation + shift taking a frame's stars onto the reference's: a coarse shift from a vote over all star
    /// pairings (the shift most pairs agree on), then nearest-neighbour pairs fitted robustly (RANSAC), refined with
    /// tighter pairs. Null when too few stars agree.
    /// </summary>
    public static double[]? AlignStars(List<(float X, float Y, float Flux)> frame, List<(float X, float Y, float Flux)> reference)
    {
        if (frame.Count < 8) return null;
        // Vote: the shift (rounded to 2 px) between bright stars that most pairs share.
        var votes = new Dictionary<(int, int), int>();
        foreach (var a in frame.Take(80))
            foreach (var b in reference.Take(80))
            {
                var key = ((int)Math.Round((b.X - a.X) / 2), (int)Math.Round((b.Y - a.Y) / 2));
                votes[key] = votes.GetValueOrDefault(key) + 1;
            }
        var best = votes.MaxBy(kv => kv.Value).Key;
        double[] m = [1, 0, best.Item1 * 2, 0, 1, best.Item2 * 2];

        foreach (var radius in new[] { 12.0, 3.0 })
        {
            var src = new List<Point2f>();
            var dst = new List<Point2f>();
            foreach (var s in frame)
            {
                var tx = m[0] * s.X + m[1] * s.Y + m[2];
                var ty = m[3] * s.X + m[4] * s.Y + m[5];
                var nearest = reference.MinBy(r => (r.X - tx) * (r.X - tx) + (r.Y - ty) * (r.Y - ty));
                if ((nearest.X - tx) * (nearest.X - tx) + (nearest.Y - ty) * (nearest.Y - ty) > radius * radius) continue;
                src.Add(new Point2f(s.X, s.Y));
                dst.Add(new Point2f(nearest.X, nearest.Y));
            }
            if (src.Count < 6) return null;
            using var inliers = new Mat();
            using var fit = Cv2.EstimateAffinePartial2D(InputArray.Create(src), InputArray.Create(dst), inliers, RobustEstimationAlgorithms.RANSAC, 2);
            if (fit is null || fit.Empty() || Cv2.CountNonZero(inliers) < 6) return null;
            m = [fit.At<double>(0, 0), fit.At<double>(0, 1), fit.At<double>(0, 2), fit.At<double>(1, 0), fit.At<double>(1, 1), fit.At<double>(1, 2)];
        }
        return m;
    }

    /// <summary>
    /// Per pixel, the mean of the frames (each warped by its transform) after dropping values beyond κσ from the
    /// pixel's own mean: pass one gathers mean and spread (Welford), pass two the clipped mean. Pixels a warped frame
    /// doesn't cover don't count.
    /// </summary>
    static float[] ClippedMean(IReadOnlyList<PhotoFile> files, double[][] transforms, int w, int h)
    {
        var n = w * h * 3;
        var mean = new float[n];
        var m2 = new float[n];
        var count = new ushort[w * h];
        foreach (var (file, t) in files.Zip(transforms))
        {
            var (data, covered) = Warped(file, t, w, h);
            Parallel.For(0, h, y =>
            {
                for (var p = y * w; p < (y + 1) * w; p++)
                {
                    if (!covered[p]) continue;
                    var k = ++count[p];
                    for (var c = 0; c < 3; c++)
                    {
                        var v = (float)data[p * 3 + c];
                        var delta = v - mean[p * 3 + c];
                        mean[p * 3 + c] += delta / k;
                        m2[p * 3 + c] += delta * (v - mean[p * 3 + c]);
                    }
                }
            });
        }
        if (files.Count < 5) return mean; // too few values for a spread to mean anything

        var sum = new float[n];
        var kept = new ushort[n];
        foreach (var (file, t) in files.Zip(transforms))
        {
            var (data, covered) = Warped(file, t, w, h);
            Parallel.For(0, h, y =>
            {
                for (var p = y * w; p < (y + 1) * w; p++)
                {
                    if (!covered[p] || count[p] < 2) continue;
                    for (var c = 0; c < 3; c++)
                    {
                        var q = p * 3 + c;
                        var sd = MathF.Sqrt(m2[q] / (count[p] - 1));
                        var v = (float)data[q];
                        if (Math.Abs(v - mean[q]) > Kappa * sd + 1) continue;
                        sum[q] += v;
                        kept[q]++;
                    }
                }
            });
        }
        for (var q = 0; q < n; q++) if (kept[q] > 0) mean[q] = sum[q] / kept[q];
        return mean;
    }

    /// <summary>A frame loaded and warped onto the reference (cubic), with which pixels it covers.</summary>
    static (ushort[] Data, bool[] Covered) Warped(PhotoFile file, double[] t, int w, int h)
    {
        var px = Renderer.Load(file.Path, 0);
        var isIdentity = t[0] == 1 && t[1] == 0 && t[2] == 0 && t[3] == 0 && t[4] == 1 && t[5] == 0;
        if (isIdentity) return (px.Data, Enumerable.Repeat(true, w * h).ToArray());
        using var src = new Mat(h, w, MatType.CV_16UC3);
        unsafe
        {
            fixed (ushort* p = px.Data) Buffer.MemoryCopy(p, (void*)src.Data, (long)px.Data.Length * 2, (long)px.Data.Length * 2);
        }
        using var m = new Mat(2, 3, MatType.CV_64FC1);
        for (var k = 0; k < 6; k++) m.Set(k / 3, k % 3, t[k]);
        using var warped = new Mat();
        Cv2.WarpAffine(src, warped, m, new OpenCvSharp.Size(w, h), InterpolationFlags.Cubic, BorderTypes.Constant, Scalar.All(0));
        using var ones = new Mat(h, w, MatType.CV_8UC1, Scalar.All(255));
        using var cov = new Mat();
        Cv2.WarpAffine(ones, cov, m, new OpenCvSharp.Size(w, h), InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.All(0));
        var data = new ushort[w * h * 3];
        unsafe
        {
            fixed (ushort* p = data) Buffer.MemoryCopy((void*)warped.Data, p, (long)data.Length * 2, (long)data.Length * 2);
        }
        var mask = new byte[w * h];
        System.Runtime.InteropServices.Marshal.Copy(cov.Data, mask, 0, mask.Length);
        return (data, mask.Select(b => b != 0).ToArray());
    }
}
