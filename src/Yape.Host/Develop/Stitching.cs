using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using NetVips;
using OpenCvSharp;
using Yape.Host.Culling;
using Yape.Host.Hosting;
using Yape.Host.Library;

namespace Yape.Host.Develop;

/// <summary>
/// "panorama": a camera turned in place (spherical warp); "scans": flat things shot from above, or a drone; or one of
/// the stacking merges (Develop/Stacking.cs): "hdr", "average", "median".
/// </summary>
public sealed record StitchRequest(long[] Ids, string Mode = "panorama");

/// <summary>Note: anything the user should know about the result (frames the stitcher left out).</summary>
public sealed record StitchResult(string Path, int Width, int Height, CropRect? Crop, string? Note = null);

/// <summary>
/// Panoramas (docs/design.md §7): OpenCV's stitcher — features, matching, bundle adjustment, warp, seams, multi-band
/// blending — on a background job, one at a time. The frames are rendered with one shared color edit first (the
/// first photo's, minus what must differ per frame or happen after: geometry, masks, healed spots, vignette, grain, blur,
/// sharpening), so seams don't show tone jumps. The result is a new photo in `yape-derived` next to the sources —
/// originals are never written — with a crop (in its sidecar, so the scan picks it up) that hides the stitcher's
/// ragged black edges; the crop is an edit like any other, so the edges can be had back.
/// </summary>
public sealed class Stitching(LibraryStore store, Scanner scanner, Events events, ILogger<Stitching> log, Ai.AiMasks? ai = null)
    : BackgroundService
{
    public const string DerivedFolder = "yape-derived";

    readonly Channel<(long Job, StitchRequest Request)> _queue = Channel.CreateUnbounded<(long, StitchRequest)>();
    readonly ConcurrentDictionary<long, TaskCompletionSource<(StitchResult? Result, long? PhotoId, string? Error)>> _done = new();
    long _next;

    /// <summary>Queues a stitch; the task completes with the new photo (or why not) — the UI listens to events instead.</summary>
    public (long Job, Task<(StitchResult? Result, long? PhotoId, string? Error)> Done) Enqueue(StitchRequest request)
    {
        var job = Interlocked.Increment(ref _next);
        var tcs = new TaskCompletionSource<(StitchResult?, long?, string?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        _done[job] = tcs;
        _queue.Writer.TryWrite((job, request));
        return (job, tcs.Task);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await foreach (var (job, request) in _queue.Reader.ReadAllAsync(ct))
        {
            var ids = request.Ids.Distinct().ToArray();
            var photos = store.Photos(null).Where(p => ids.Contains(p.Id)).ToList();
            var files = ids.Select(store.File).OfType<PhotoFile>().ToList();
            events.Publish(new { type = "stitch", job, state = "running", count = files.Count, mode = request.Mode });
            (StitchResult?, long?, string?) outcome;
            try
            {
                if (files.Count < 2) throw new StitchException("Pick at least two overlapping photos.");
                var folder = Path.Combine(Path.GetDirectoryName(files[0].Path)!, DerivedFolder);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var result = await Task.Run(() => request.Mode switch
                {
                    Astro.Sky or Astro.SkyAndGround => Astro.Stack(files, request.Mode, folder, SkyMaskOf(files[files.Count / 2])),
                    _ when Stacking.Methods.Contains(request.Mode) => Stacking.Merge(files, request.Mode, folder),
                    _ => Stitch(files, request.Mode, folder, ai),
                }, ct);
                log.LogInformation("{Mode}: {Count} photos into {Path} ({W}×{H}) in {Ms} ms", request.Mode, files.Count, result.Path, result.Width,
                    result.Height, sw.ElapsedMilliseconds);
                // The new file is in the library folder's tree: a scan adds it, crop and all (from its sidecar).
                var folderId = photos.First().FolderId;
                scanner.Enqueue(folderId);
                var photoId = await WaitForPhoto(folderId, result.Path, ct);
                outcome = (result, photoId, null);
                events.Publish(new { type = "stitch", job, state = "done", photoId, path = result.Path, mode = request.Mode, note = result.Note });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                var message = e is StitchException or Stacking.StackException ? e.Message : $"Merging failed: {e.Message}";
                log.LogWarning(e, "Stitch job {Job} failed", job);
                outcome = (null, null, message);
                events.Publish(new { type = "stitch", job, state = "failed", error = message });
            }
            if (_done.TryRemove(job, out var tcs)) tcs.TrySetResult(outcome);
        }
    }

    /// <summary>The sky mask of a frame (the AI one), sampled over its upright pixels; null without the sky model.</summary>
    Func<int, int, float>? SkyMaskOf(PhotoFile file)
    {
        if (ai?.Get(file.Path, file.Fingerprint, Mask.Sky) is not { } map) return null;
        var (w, h) = Renderer.UprightSize(file.Path);
        return (x, y) => map.Sample((x + 0.5) / w, (y + 0.5) / h);
    }

    async Task<long?> WaitForPhoto(long folderId, string path, CancellationToken ct)
    {
        var full = Path.GetFullPath(path);
        for (var i = 0; i < 240; i++)
        {
            var hit = store.Photos(folderId).FirstOrDefault(p => store.File(p.Id) is { } f && Path.GetFullPath(f.Path) == full);
            if (hit is not null) return hit.Id;
            await Task.Delay(250, ct);
        }
        return null;
    }

    sealed class StitchException(string message) : Exception(message);

    /// <summary>The color part of an edit, shared by every frame: what may not differ between frames, or comes after stitching, is left out.</summary>
    public static Recipe SharedEdit(Recipe r) => (r with
    {
        Rotate = 0,
        Angle = 0,
        Crop = null,
        Masks = null,
        Heal = null,
        Vignette = 0,
        Grain = 0,
        Blur = 0,
        BlurRange = null,
        FocusX = null,
        FocusY = null,
        Sharpening = 0,
    }).Clamped();

    /// <summary>Stitches the files into a new image in `folder`. Public for tests; runs on the caller's thread.</summary>
    public static StitchResult Stitch(IReadOnlyList<PhotoFile> files, string mode, string folder, Ai.AiMasks? ai = null)
    {
        var shared = SharedEdit(files[0].Recipe);
        var frames = new List<Mat>();
        try
        {
            foreach (var f in files)
            {
                var px = Renderer.Load(f.Path, 0);
                if (!shared.IsNeutral) px = Renderer.Apply(px, shared, 1, ai: ai is null ? null : k => ai.Get(f.Path, f.Fingerprint, k));
                frames.Add(ToMat(px));
            }

            using var pano = new Mat();
            // The stitcher quietly drops frames it can't connect with confidence. OpenCV can't compose such a set
            // (one check wants the kept count, its indexing the original one — an access violation), so when it drops
            // any, it starts over with just the ones it kept, until it keeps them all. Need at least two.
            var kept = Enumerable.Range(0, frames.Count).ToList();
            Stitcher stitcher;
            while (true)
            {
                stitcher = Stitcher.Create(mode == "scans" ? Stitcher.Mode.Scans : Stitcher.Mode.Panorama);
                var round = kept.Select(i => frames[i]).ToList();
                var estimated = stitcher.EstimateTransform(round);
                if (estimated != Stitcher.Status.OK)
                {
                    stitcher.Dispose();
                    throw new StitchException(Explain(estimated));
                }
                var component = stitcher.Component.ToArray();
                if (component.Length < 2)
                {
                    stitcher.Dispose();
                    throw new StitchException(Explain(Stitcher.Status.ErrorNeedMoreImgs));
                }
                if (component.Length == round.Count) break;
                kept = component.Select(i => kept[i]).ToList();
                stitcher.Dispose();
            }
            using var _ = stitcher;
            var used = kept.ToArray();
            var left = Enumerable.Range(0, files.Count).Except(used).Select(i => Path.GetFileName(files[i].Path)).ToList();
            var keptFrames = used.Select(i => frames[i]).ToList();
            Stitcher.Status status;
            var note = left.Count == 0 ? null
                : $"Used {used.Length} of {files.Count} photos: {string.Join(", ", left)} didn't overlap enough with the rest.";

            // A trial at a tenth of a megapixel before the real thing: when the matches were wrong, the "panorama" is
            // a distorted canvas many times bigger than the photos could cover — refused in a second instead of
            // composed for minutes (seen: three frames, 32293×16057 px, mostly black).
            // (The frames are passed again: OpenCvSharp's overload without them composes from images it no longer
            // holds — an access violation that takes the whole process down.)
            stitcher.CompositingResol = 0.1;
            using (var trial = new Mat())
            {
                status = stitcher.ComposePanorama(keptFrames, trial);
                if (status != Stitcher.Status.OK) throw new StitchException(Explain(status));
                var ratio = trial.Rows * (double)trial.Cols / (used.Length * 0.1e6);
                if (ratio > 2.2)
                    throw new StitchException("These photos don't fit together as a panorama: the best match OpenCV found " +
                                              $"would warp them into a canvas {ratio:0.#}× bigger than they could cover. Are they " +
                                              "taken from one spot, overlapping by about a third? For flat things, try \"scans\".");
            }
            stitcher.CompositingResol = Stitcher.ORIG_RESOL;
            status = stitcher.ComposePanorama(keptFrames, pano);
            if (status != Stitcher.Status.OK) throw new StitchException(Explain(status));

            var (w, h) = (pano.Cols, pano.Rows);
            var rgb = FromMat(pano);
            var crop = InnerCrop(rgb, w, h);

            Directory.CreateDirectory(folder);
            var tiff = files.Any(f => Path.GetExtension(f.Path).ToLowerInvariant() is ".tif" or ".tiff");
            var stem = $"{Path.GetFileNameWithoutExtension(files[0].Path)}-{Path.GetFileNameWithoutExtension(files[^1].Path)} panorama";
            var path = FreeName(folder, stem, tiff ? ".tif" : ".jpg");
            using (var img = Image.NewFromMemory(rgb, w, h, 3, Enums.BandFormat.Uchar))
            using (var tagged = Exporter.WithMetadata(img.Copy(interpretation: Enums.Interpretation.Srgb), files[0].Path, gps: true))
            {
                var part = path + ".part";
                if (tiff) tagged.Tiffsave(part, compression: Enums.ForeignTiffCompression.Deflate, predictor: Enums.ForeignTiffPredictor.Horizontal);
                else tagged.Jpegsave(part, q: 95, subsampleMode: Enums.ForeignSubsample.Off);
                File.Move(part, path);
            }
            // The crop rides in the sidecar: the scan seeds the new photo's edit from it (MarksStore.Seed).
            if (crop is not null)
                Sidecars.Write(Sidecars.PathFor(path), new Marks(0, 0, null, new Recipe { Crop = crop }.Clamped().ToJson()));
            return new StitchResult(path, w, h, crop, note);
        }
        finally
        {
            foreach (var m in frames) m.Dispose();
        }
    }

    static string Explain(Stitcher.Status status) => status switch
    {
        Stitcher.Status.ErrorNeedMoreImgs =>
            "These photos don't overlap enough to stitch (they need about a third in common, neighbour to neighbour).",
        Stitcher.Status.ErrorHomographyEstFail =>
            "Couldn't work out how these photos fit together. Too little overlap, or too little detail in it (sky, water)?",
        Stitcher.Status.ErrorCameraParamsAdjustFail =>
            "The photos matched, but not consistently enough to build a panorama. Try fewer, or the \"scans\" mode for flat things.",
        _ => $"OpenCV couldn't stitch these ({status}).",
    };

    /// <summary>16-bit RGB → OpenCV's 8-bit BGR (the stitcher works in 8 bits).</summary>
    internal static Mat ToMat(Pixels px)
    {
        var bytes = new byte[px.Width * px.Height * 3];
        Parallel.For(0, px.Height, y =>
        {
            for (var i = y * px.Width; i < (y + 1) * px.Width; i++)
            {
                var k = i * 3;
                bytes[k] = (byte)(px.Data[k + 2] >> 8);
                bytes[k + 1] = (byte)(px.Data[k + 1] >> 8);
                bytes[k + 2] = (byte)(px.Data[k] >> 8);
            }
        });
        var mat = new Mat(px.Height, px.Width, MatType.CV_8UC3);
        Marshal.Copy(bytes, 0, mat.Data, bytes.Length);
        return mat;
    }

    internal static byte[] FromMat(Mat bgr)
    {
        // Marshal.Copy needs the rows back to back; the stitcher's result normally is, a view wouldn't be.
        using var cont = bgr.IsContinuous() ? null : bgr.Clone();
        var src = cont ?? bgr;
        var bytes = new byte[src.Rows * src.Cols * 3];
        Marshal.Copy(src.Data, bytes, 0, bytes.Length);
        for (var k = 0; k < bytes.Length; k += 3) (bytes[k], bytes[k + 2]) = (bytes[k + 2], bytes[k]);
        return bytes;
    }

    /// <summary>
    /// The largest upright rectangle without the stitcher's empty (black) surround, as a crop. The surround is what
    /// pure black reaches from the edges (black inside the photo stays), found on a ≤ 1000 px copy; then the
    /// largest rectangle of the rest (the histogram method), pulled in a hair so no black edge survives scaling.
    /// Null when there's nothing to cut.
    /// </summary>
    public static CropRect? InnerCrop(byte[] rgb, int w, int h)
    {
        var s = Math.Max(1, (int)Math.Ceiling(Math.Max(w, h) / 1000.0));
        var (sw, sh) = ((w + s - 1) / s, (h + s - 1) / s);
        // A low-res cell is empty only if every pixel it covers is (near) black: edges stay generous.
        var black = new bool[sw * sh];
        for (var y = 0; y < sh; y++)
            for (var x = 0; x < sw; x++)
            {
                var all = true;
                for (var yy = y * s; yy < Math.Min(h, y * s + s) && all; yy++)
                    for (var xx = x * s; xx < Math.Min(w, x * s + s); xx++)
                    {
                        var k = (yy * w + xx) * 3;
                        if (rgb[k] > 3 || rgb[k + 1] > 3 || rgb[k + 2] > 3) { all = false; break; }
                    }
                black[y * sw + x] = all;
            }
        var outside = new bool[sw * sh];
        var stack = new Stack<int>();
        void Seed(int i)
        {
            if (black[i] && !outside[i]) { outside[i] = true; stack.Push(i); }
        }
        for (var x = 0; x < sw; x++) { Seed(x); Seed((sh - 1) * sw + x); }
        for (var y = 0; y < sh; y++) { Seed(y * sw); Seed(y * sw + sw - 1); }
        while (stack.TryPop(out var i))
        {
            var (x, y) = (i % sw, i / sw);
            if (x > 0) Seed(i - 1);
            if (x < sw - 1) Seed(i + 1);
            if (y > 0) Seed(i - sw);
            if (y < sh - 1) Seed(i + sw);
        }
        if (!outside.Any(o => o)) return null;

        // Largest rectangle of inside cells: per row, column heights, then the largest rectangle in that histogram.
        var heights = new int[sw];
        (int Area, int X, int Y, int W, int H) best = (0, 0, 0, 0, 0);
        var st = new Stack<int>();
        for (var y = 0; y < sh; y++)
        {
            for (var x = 0; x < sw; x++) heights[x] = outside[y * sw + x] ? 0 : heights[x] + 1;
            st.Clear();
            for (var x = 0; x <= sw; x++)
            {
                var hx = x == sw ? 0 : heights[x];
                while (st.Count > 0 && heights[st.Peek()] >= hx)
                {
                    var top = st.Pop();
                    var height = heights[top];
                    var left = st.Count == 0 ? 0 : st.Peek() + 1;
                    var area = height * (x - left);
                    if (area > best.Area) best = (area, left, y - height + 1, x - left, height);
                }
                st.Push(x);
            }
        }
        if (best.Area == 0) return null;
        // A low-res cell in from each side: its full-res pixels may still touch the surround.
        var (bx, by, bw, bh) = (best.X + 1, best.Y + 1, Math.Max(1, best.W - 2), Math.Max(1, best.H - 2));
        return new CropRect((double)bx * s / w, (double)by * s / h, Math.Min(1, (double)bw * s / w), Math.Min(1, (double)bh * s / h));
    }

    internal static string FreeName(string folder, string stem, string ext)
    {
        var path = Path.Combine(folder, stem + ext);
        for (var n = 2; File.Exists(path) || File.Exists(path + ".part"); n++) path = Path.Combine(folder, $"{stem} {n}{ext}");
        return path;
    }
}

public static class StitchEndpoints
{
    /// <summary>Queues a stitch of these photos; progress and the result come as `stitch` events.</summary>
    public static void MapStitchEndpoints(this IEndpointRouteBuilder app) =>
        app.MapPost("/api/stitch", (StitchRequest req, Stitching stitching) =>
        {
            if (req.Ids is not { Length: >= 2 }) return Results.BadRequest(new { error = "Pick at least two overlapping photos." });
            if (req.Mode is not ("panorama" or "scans" or Astro.Sky or Astro.SkyAndGround) && !Stacking.Methods.Contains(req.Mode))
                return Results.BadRequest(new { error = "mode is panorama, scans, hdr, average, median, superres, astro or astro-ground." });
            var (job, _) = stitching.Enqueue(req);
            return Results.Accepted(value: new { job });
        });
}
