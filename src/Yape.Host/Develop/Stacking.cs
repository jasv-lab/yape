using System.Runtime.InteropServices;
using NetVips;
using OpenCvSharp;
using Yape.Host.Culling;
using Yape.Host.Library;

namespace Yape.Host.Develop;

/// <summary>
/// Merging frames of one scene into a new photo (docs/design.md §7, *Stacking*): the frames are aligned to a reference
/// (features and a homography, so a handheld burst works), then merged —
///   hdr      exposure fusion (Mertens): each pixel from the frames where it's best exposed, no tone-mapping look;
///   average  the mean: a long exposure (silky water, light trails) and much less noise;
///   median   the median: whatever moved through (people, cars) goes, what stayed stays;
///   superres twice the resolution from a handheld burst: every frame's pixels placed on a 2× grid where they
///            belong (drizzle), averaged — detail between pixels comes from the other frames, not invented.
/// Like a panorama, the result is a new photo in `yape-derived` with a crop edit to the area every frame covers.
/// </summary>
public static class Stacking
{
    public const string Hdr = "hdr", Average = "average", Median = "median", SuperRes = "superres";
    public static readonly string[] Methods = [Hdr, Average, Median, SuperRes];

    /// <summary>Feature detection happens on copies this big: plenty for a homography, quick.</summary>
    const int AlignSize = 1600;
    /// <summary>Upscaling needs sub-pixel alignment: features found nearly at full size, thousands of them.</summary>
    const int FineAlignSize = 4096;
    /// <summary>The biggest upscaled photo (pixels): beyond, the 2× grid's sums need gigabytes.</summary>
    const long MaxSuperRes = 120_000_000;
    const int MinInliers = 25;

    public sealed class StackException(string message) : Exception(message);

    /// <summary>Merges the files in `folder`. Public for tests; runs on the caller's thread.</summary>
    public static StitchResult Merge(IReadOnlyList<PhotoFile> files, string method, string folder)
    {
        if (files.Count < 2) throw new StackException("Pick at least two photos of the same scene.");
        if (method == Median && files.Count < 3) throw new StackException("Removing moving things needs at least three photos.");

        if (method == SuperRes) return UpscaleFromBurst(files, folder);
        var frames = files.Select(f => Renderer.Load(f.Path, 0)).ToList();
        var (w, h) = (frames[0].Width, frames[0].Height);
        if (frames.Any(f => f.Width != w || f.Height != h))
            throw new StackException("These photos aren't the same size, so they're not frames of one burst.");

        // The reference: for HDR the middle exposure (the others are aligned to the best-lit one), else the middle frame.
        var reference = method == Hdr
            ? frames.Select((f, i) => (Mean: MeanLevel(f), Index: i)).OrderBy(x => x.Mean).ElementAt(frames.Count / 2).Index
            : frames.Count / 2;

        var aligned = new List<Mat>(frames.Count);
        using var coverage = new Mat(h, w, MatType.CV_8UC1, Scalar.All(255));
        try
        {
            using var refGray = AlignGray(frames[reference], out var refScale);
            for (var i = 0; i < frames.Count; i++)
            {
                using var src = ToMat16(frames[i]);
                if (i == reference)
                {
                    aligned.Add(src.Clone());
                    continue;
                }
                using var gray = AlignGray(frames[i], out var scale);
                using var homography = Homography(gray, refGray, scale, refScale)
                    ?? throw new StackException($"{Path.GetFileName(files[i].Path)} couldn't be lined up with the others. " +
                                                "Is it the same scene, with enough detail in common?");
                var warped = new Mat();
                Cv2.WarpPerspective(src, warped, homography, new OpenCvSharp.Size(w, h), InterpolationFlags.Cubic, BorderTypes.Constant, Scalar.All(0));
                aligned.Add(warped);
                using var ones = new Mat(h, w, MatType.CV_8UC1, Scalar.All(255));
                using var covered = new Mat();
                Cv2.WarpPerspective(ones, covered, homography, new OpenCvSharp.Size(w, h), InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.All(0));
                Cv2.Min(coverage, covered, coverage);
            }

            var rgb16 = method switch
            {
                Hdr => Fuse(aligned),
                Average => Mean(aligned),
                _ => MedianOf(aligned),
            };

            var crop = CoverageCrop(coverage, w, h);
            var stem = $"{Path.GetFileNameWithoutExtension(files[0].Path)}-{Path.GetFileNameWithoutExtension(files[^1].Path)} " +
                       method switch { Hdr => "HDR", Average => "long exposure", _ => "clean" };
            Directory.CreateDirectory(folder);
            // Fusion and averaging make new in-between tones: 16-bit TIFF keeps them. A median only picks existing values.
            var tiff = method != Median || files.Any(f => Path.GetExtension(f.Path).ToLowerInvariant() is ".tif" or ".tiff");
            var path = Stitching.FreeName(folder, stem, tiff ? ".tif" : ".jpg");
            using (var img = Image.NewFromMemory(rgb16, w, h, 3, Enums.BandFormat.Ushort))
            using (var typed = img.Copy(interpretation: Enums.Interpretation.Rgb16))
            using (var tagged = Exporter.WithMetadata(typed, files[reference].Path, gps: true))
            {
                var part = path + ".part";
                if (tiff) tagged.Tiffsave(part, compression: Enums.ForeignTiffCompression.Deflate, predictor: Enums.ForeignTiffPredictor.Horizontal);
                else
                {
                    using var srgb = tagged.Colourspace(Enums.Interpretation.Srgb);
                    srgb.Jpegsave(part, q: 95, subsampleMode: Enums.ForeignSubsample.Off);
                }
                File.Move(part, path);
            }
            if (crop is not null)
                Sidecars.Write(Sidecars.PathFor(path), new Marks(0, 0, null, new Recipe { Crop = crop }.Clamped().ToJson()));
            return new StitchResult(path, w, h, crop);
        }
        finally
        {
            foreach (var m in aligned) m.Dispose();
        }
    }

    /// <summary>
    /// Twice the resolution from a handheld burst (drizzle): each frame is aligned to the middle one with features
    /// found near full size (thousands of matches average their errors to a fraction of a pixel), then every one of
    /// its pixels is splatted onto the 2× grid — bilinear weights at the exact spot its homography puts it. A sharp
    /// 2× of the reference fills in where frames left gaps; a light sharpening at the end takes off the softness
    /// the splatting adds. Frames are loaded one at a time.
    /// </summary>
    static StitchResult UpscaleFromBurst(IReadOnlyList<PhotoFile> files, string folder)
    {
        if (files.Count < 4) throw new StackException("Upscaling needs at least four frames of a handheld burst (8 or more is better).");
        var reference = files.Count / 2;
        var refPx = Renderer.Load(files[reference].Path, 0);
        var (w, h) = (refPx.Width, refPx.Height);
        var (W, H) = (w * 2, h * 2);
        if ((long)W * H > MaxSuperRes)
            throw new StackException($"That would be a {W}×{H} photo; the most is {MaxSuperRes / 1_000_000} MP. Crop the frames first, or stack them.");

        var sum = new float[(long)W * H * 3];
        var weight = new float[(long)W * H];
        using var coverage = new Mat(h, w, MatType.CV_8UC1, Scalar.All(255));
        using var refGray = AlignGray(refPx, out var refScale, FineAlignSize);
        for (var i = 0; i < files.Count; i++)
        {
            var px = i == reference ? refPx : Renderer.Load(files[i].Path, 0);
            if (px.Width != w || px.Height != h)
                throw new StackException("These photos aren't the same size, so they're not frames of one burst.");
            double[] hm;
            if (i == reference) hm = [1, 0, 0, 0, 1, 0, 0, 0, 1];
            else
            {
                using var gray = AlignGray(px, out var scale, FineAlignSize);
                using var hmat = Homography(gray, refGray, scale, refScale)
                    ?? throw new StackException($"{Path.GetFileName(files[i].Path)} couldn't be lined up with the others. " +
                                                "Is it the same scene, with enough detail in common?");
                hm = new double[9];
                for (var k = 0; k < 9; k++) hm[k] = hmat.At<double>(k / 3, k % 3);
                using var ones = new Mat(h, w, MatType.CV_8UC1, Scalar.All(255));
                using var covered = new Mat();
                Cv2.WarpPerspective(ones, covered, hmat, new OpenCvSharp.Size(w, h), InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.All(0));
                Cv2.Min(coverage, covered, coverage);
            }
            Splat(px, hm, sum, weight, W, H);
        }

        // Where frames left gaps (and as a gentle prior everywhere), a smooth 2× of the reference.
        using var refImg = refPx.ToImage();
        using var up = refImg.Resize(2, kernel: Enums.Kernel.Lanczos3);
        var prior = Pixels.From(up);
        var result = new ushort[(long)W * H * 3];
        const float priorWeight = 0.15f;
        Parallel.For(0, H, y =>
        {
            for (var x = 0; x < W; x++)
            {
                var o = (long)y * W + x;
                var px2 = Math.Min(x, prior.Width - 1) + Math.Min(y, prior.Height - 1) * prior.Width;
                var wt = weight[o] + priorWeight;
                for (var c = 0; c < 3; c++)
                    result[o * 3 + c] = (ushort)Math.Clamp((sum[o * 3 + c] + prior.Data[px2 * 3 + c] * priorWeight) / wt + 0.5f, 0, 65535);
            }
        });
        // Splatting softens a little: sharpening at the output's own scale takes it back.
        Detail.Apply(result, W, H, 0, 0.35);

        var crop = CoverageCrop(coverage, w, h);
        var stem = $"{Path.GetFileNameWithoutExtension(files[0].Path)}-{Path.GetFileNameWithoutExtension(files[^1].Path)} 2x";
        Directory.CreateDirectory(folder);
        var path = Stitching.FreeName(folder, stem, ".tif");
        using (var img = Image.NewFromMemory(result, W, H, 3, Enums.BandFormat.Ushort))
        using (var typed = img.Copy(interpretation: Enums.Interpretation.Rgb16))
        using (var tagged = Exporter.WithMetadata(typed, files[reference].Path, gps: true))
        {
            var part = path + ".part";
            tagged.Tiffsave(part, compression: Enums.ForeignTiffCompression.Deflate, predictor: Enums.ForeignTiffPredictor.Horizontal);
            File.Move(part, path);
        }
        if (crop is not null)
            Sidecars.Write(Sidecars.PathFor(path), new Marks(0, 0, null, new Recipe { Crop = crop }.Clamped().ToJson()));
        return new StitchResult(path, W, H, crop);
    }

    /// <summary>
    /// Adds every pixel of `px` to the 2× grid where homography `hm` (frame px → reference px) puts it, with bilinear
    /// weights. Row bands far apart run in parallel (a band's pixels only land near its own rows, give or take a
    /// handheld tilt), in two passes so neighbouring bands never write at once.
    /// </summary>
    static void Splat(Pixels px, double[] hm, float[] sum, float[] weight, int W, int H)
    {
        var (w, h) = (px.Width, px.Height);
        const int band = 256;
        var bands = (h + band - 1) / band;
        for (var pass = 0; pass < 2; pass++)
            Parallel.For(0, (bands + 1 - pass) / 2, b =>
            {
                var y0 = (b * 2 + pass) * band;
                for (var y = y0; y < Math.Min(h, y0 + band); y++)
                    for (var x = 0; x < w; x++)
                    {
                        double fx = x + 0.5, fy = y + 0.5;
                        var d = hm[6] * fx + hm[7] * fy + hm[8];
                        // On the 2× grid, in pixel-index space (centers at i + 0.5).
                        var u = (hm[0] * fx + hm[1] * fy + hm[2]) / d * 2 - 0.5;
                        var v = (hm[3] * fx + hm[4] * fy + hm[5]) / d * 2 - 0.5;
                        var i0 = (int)Math.Floor(u);
                        var j0 = (int)Math.Floor(v);
                        if (i0 < -1 || j0 < -1 || i0 >= W || j0 >= H) continue;
                        var tx = (float)(u - i0);
                        var ty = (float)(v - j0);
                        var k = (y * w + x) * 3;
                        float r = px.Data[k], g = px.Data[k + 1], bl = px.Data[k + 2];
                        for (var dj = 0; dj < 2; dj++)
                            for (var di = 0; di < 2; di++)
                            {
                                int ii = i0 + di, jj = j0 + dj;
                                if (ii < 0 || jj < 0 || ii >= W || jj >= H) continue;
                                var wt = (di == 0 ? 1 - tx : tx) * (dj == 0 ? 1 - ty : ty);
                                var o = (long)jj * W + ii;
                                sum[o * 3] += r * wt;
                                sum[o * 3 + 1] += g * wt;
                                sum[o * 3 + 2] += bl * wt;
                                weight[o] += wt;
                            }
                    }
            });
    }

    static double MeanLevel(Pixels px)
    {
        long sum = 0;
        for (var i = 1; i < px.Data.Length; i += 3 * 97) sum += px.Data[i];
        return sum / (double)(px.Data.Length / (3 * 97));
    }

    /// <summary>16-bit RGB → OpenCV 16-bit BGR.</summary>
    static Mat ToMat16(Pixels px)
    {
        var bgr = new ushort[px.Data.Length];
        Parallel.For(0, px.Height, y =>
        {
            for (var i = y * px.Width * 3; i < (y + 1) * px.Width * 3; i += 3)
            {
                bgr[i] = px.Data[i + 2];
                bgr[i + 1] = px.Data[i + 1];
                bgr[i + 2] = px.Data[i];
            }
        });
        var mat = new Mat(px.Height, px.Width, MatType.CV_16UC3);
        CopyToMat(bgr, mat);
        return mat;
    }

    static unsafe void CopyToMat(ushort[] src, Mat mat)
    {
        fixed (ushort* p = src) Buffer.MemoryCopy(p, (void*)mat.Data, (long)src.Length * 2, (long)src.Length * 2);
    }

    static unsafe ushort[] FromMat16(Mat bgr)
    {
        var n = bgr.Rows * bgr.Cols * 3;
        var data = new ushort[n];
        fixed (ushort* p = data) Buffer.MemoryCopy((void*)bgr.Data, p, (long)n * 2, (long)n * 2);
        for (var k = 0; k < n; k += 3) (data[k], data[k + 2]) = (data[k + 2], data[k]);
        return data;
    }

    /// <summary>
    /// A small, contrast-equalized gray copy for feature matching: equalizing (CLAHE) lets frames of different
    /// exposure — HDR brackets — find the same corners.
    /// </summary>
    static Mat AlignGray(Pixels px, out double scale, int size = AlignSize)
    {
        scale = Math.Min(1, size / (double)Math.Max(px.Width, px.Height));
        using var full = Stitching.ToMat(px);
        using var small = new Mat();
        Cv2.Resize(full, small, new OpenCvSharp.Size(), scale, scale, InterpolationFlags.Area);
        using var gray = new Mat();
        Cv2.CvtColor(small, gray, ColorConversionCodes.BGR2GRAY);
        using var clahe = Cv2.CreateCLAHE(3, new OpenCvSharp.Size(8, 8));
        var eq = new Mat();
        clahe.Apply(gray, eq);
        return eq;
    }

    /// <summary>The homography taking full-size frame pixels onto the reference's, or null when they don't match.</summary>
    static Mat? Homography(Mat frame, Mat reference, double frameScale, double refScale)
    {
        using var orb = ORB.Create(5000);
        using var d1 = new Mat();
        using var d2 = new Mat();
        orb.DetectAndCompute(frame, null, out var k1, d1);
        orb.DetectAndCompute(reference, null, out var k2, d2);
        if (k1.Length < MinInliers || k2.Length < MinInliers) return null;
        using var matcher = new BFMatcher(NormTypes.Hamming, crossCheck: true);
        var matches = matcher.Match(d1, d2).OrderBy(m => m.Distance).Take(1500).ToArray();
        if (matches.Length < MinInliers) return null;
        var src = matches.Select(m => new Point2d(k1[m.QueryIdx].Pt.X / frameScale, k1[m.QueryIdx].Pt.Y / frameScale)).ToArray();
        var dst = matches.Select(m => new Point2d(k2[m.TrainIdx].Pt.X / refScale, k2[m.TrainIdx].Pt.Y / refScale)).ToArray();
        using var mask = new Mat();
        var hmat = Cv2.FindHomography(InputArray.Create(src), InputArray.Create(dst), HomographyMethods.Ransac, 3 / refScale, mask);
        if (hmat.Empty() || Cv2.CountNonZero(mask) < MinInliers)
        {
            hmat.Dispose();
            return null;
        }
        return hmat;
    }

    /// <summary>Mertens exposure fusion (8-bit in, float out) → 16-bit RGB.</summary>
    static ushort[] Fuse(List<Mat> frames16)
    {
        var eight = frames16.Select(f =>
        {
            var m = new Mat();
            f.ConvertTo(m, MatType.CV_8UC3, 1 / 257.0);
            return m;
        }).ToList();
        try
        {
            using var merge = MergeMertens.Create();
            using var fused = new Mat();
            merge.Process(eight, fused);
            using var out16 = new Mat();
            fused.ConvertTo(out16, MatType.CV_16UC3, 65535);
            return FromMat16(out16);
        }
        finally
        {
            foreach (var m in eight) m.Dispose();
        }
    }

    /// <summary>The mean of every frame that covers each pixel (black borders from aligning don't count).</summary>
    static ushort[] Mean(List<Mat> frames16)
    {
        var data = frames16.Select(FromMat16).ToList();
        var n = data[0].Length;
        var result = new ushort[n];
        Parallel.For(0, n / 3 / 4096 + 1, chunk =>
        {
            var end = Math.Min(n / 3, (chunk + 1) * 4096);
            for (var p = chunk * 4096; p < end; p++)
            {
                int r = 0, g = 0, b = 0, count = 0;
                foreach (var d in data)
                {
                    var k = p * 3;
                    if (d[k] == 0 && d[k + 1] == 0 && d[k + 2] == 0) continue; // outside this frame
                    r += d[k]; g += d[k + 1]; b += d[k + 2]; count++;
                }
                if (count == 0) continue;
                result[p * 3] = (ushort)(r / count);
                result[p * 3 + 1] = (ushort)(g / count);
                result[p * 3 + 2] = (ushort)(b / count);
            }
        });
        return result;
    }

    /// <summary>Per pixel, the frame whose brightness is the median there (whole pixels, so colors stay real).</summary>
    static ushort[] MedianOf(List<Mat> frames16)
    {
        var data = frames16.Select(FromMat16).ToList();
        var n = data[0].Length;
        var result = new ushort[n];
        Parallel.For(0, n / 3 / 4096 + 1, chunk =>
        {
            var lum = new (int L, int F)[data.Count];
            var end = Math.Min(n / 3, (chunk + 1) * 4096);
            for (var p = chunk * 4096; p < end; p++)
            {
                var k = p * 3;
                var count = 0;
                for (var f = 0; f < data.Count; f++)
                {
                    var d = data[f];
                    if (d[k] == 0 && d[k + 1] == 0 && d[k + 2] == 0) continue;
                    lum[count++] = (2126 * d[k] + 7152 * d[k + 1] + 722 * d[k + 2], f);
                }
                if (count == 0) continue;
                Array.Sort(lum, 0, count);
                var pick = data[lum[count / 2].F];
                result[k] = pick[k];
                result[k + 1] = pick[k + 1];
                result[k + 2] = pick[k + 2];
            }
        });
        return result;
    }

    /// <summary>The crop to the area every frame covers (none if they all cover everything).</summary>
    static CropRect? CoverageCrop(Mat coverage, int w, int h)
    {
        if (Cv2.CountNonZero(coverage) == w * h) return null;
        var bytes = new byte[w * h * 3];
        var mask = new byte[w * h];
        Marshal.Copy(coverage.Data, mask, 0, mask.Length);
        for (var i = 0; i < mask.Length; i++)
            if (mask[i] != 0) bytes[i * 3] = bytes[i * 3 + 1] = bytes[i * 3 + 2] = 128;
        return Stitching.InnerCrop(bytes, w, h);
    }
}
