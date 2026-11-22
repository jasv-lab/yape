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
///   median   the median: whatever moved through (people, cars) goes, what stayed stays.
/// Like a panorama, the result is a new photo in `yape-derived` with a crop edit to the area every frame covers.
/// </summary>
public static class Stacking
{
    public const string Hdr = "hdr", Average = "average", Median = "median";
    public static readonly string[] Methods = [Hdr, Average, Median];

    /// <summary>Feature detection happens on copies this big: plenty for a homography, quick.</summary>
    const int AlignSize = 1600;
    const int MinInliers = 25;

    public sealed class StackException(string message) : Exception(message);

    /// <summary>Merges the files in `folder`. Public for tests; runs on the caller's thread.</summary>
    public static StitchResult Merge(IReadOnlyList<PhotoFile> files, string method, string folder)
    {
        if (files.Count < 2) throw new StackException("Pick at least two photos of the same scene.");
        if (method == Median && files.Count < 3) throw new StackException("Removing moving things needs at least three photos.");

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
    static Mat AlignGray(Pixels px, out double scale)
    {
        scale = Math.Min(1, AlignSize / (double)Math.Max(px.Width, px.Height));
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
