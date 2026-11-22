using System.Threading.Channels;
using NetVips;
using Yape.Host.Hosting;
using Yape.Host.Library;

namespace Yape.Host.Develop;

/// <summary>What to export and how (docs/design.md §8). LongEdge 0 = full size.</summary>
public sealed record ExportRequest(
    long[] Ids,
    string? Folder = null,
    string Format = "jpeg",
    int Quality = 90,
    int LongEdge = 0,
    bool Metadata = true,
    bool Gps = false);

/// <summary>
/// Renders photos with their recipes at full quality into a folder you chose — never next to the
/// originals by default, never over an existing file. Runs in the background; progress goes out as events.
/// JPEG (8-bit) or TIFF (16-bit, for printing or handing on), sRGB with its profile embedded, the capture
/// EXIF kept (orientation reset, since the pixels are upright now; GPS left out unless asked for).
/// </summary>
public sealed class Exporter(LibraryStore store, Events events, ILogger<Exporter> log, Ai.AiMasks? ai = null) : BackgroundService
{
    readonly Channel<(ExportRequest Request, string Folder)> _queue = Channel.CreateUnbounded<(ExportRequest, string)>();

    public static string DefaultFolder
    {
        get
        {
            var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            if (string.IsNullOrEmpty(pictures))
                pictures = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Pictures");
            return Path.Combine(pictures, "yape exports");
        }
    }

    public string LastFolder { get; private set; } = DefaultFolder;

    public string? Validate(ExportRequest r)
    {
        if (r.Ids is not { Length: > 0 }) return "No photos to export.";
        if (r.Format is not ("jpeg" or "tiff")) return "Format is jpeg or tiff.";
        if (r.Quality is < 1 or > 100) return "Quality is 1–100.";
        if (r.LongEdge is < 0 or > 30000) return "Long edge is 0 (full size) to 30000 px.";
        return null;
    }

    public string Enqueue(ExportRequest r)
    {
        var folder = Path.GetFullPath(string.IsNullOrWhiteSpace(r.Folder) ? LastFolder : r.Folder);
        LastFolder = folder;
        _queue.Writer.TryWrite((r, folder));
        return folder;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await foreach (var (request, folder) in _queue.Reader.ReadAllAsync(ct))
        {
            Directory.CreateDirectory(folder);
            var done = 0;
            var failed = new List<string>();
            events.Publish(new { type = "export", done, total = request.Ids.Length, folder, failed });
            await Parallel.ForEachAsync(request.Ids, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = ct }, (id, _) =>
            {
                try
                {
                    if (store.File(id) is { } file) ExportOne(file, id, request, folder, ai is null ? null : k => ai.Get(file.Path, file.Fingerprint, k));
                }
                catch (Exception e) when (e is VipsException or IOException or UnauthorizedAccessException)
                {
                    log.LogWarning("Export of photo {Id} failed: {Message}", id, e.Message);
                    lock (failed) failed.Add(e.Message);
                }
                var n = Interlocked.Increment(ref done);
                events.Publish(new { type = "export", done = n, total = request.Ids.Length, folder, failed = failed.ToArray() });
                return ValueTask.CompletedTask;
            });
        }
    }

    /// <summary>Renders and writes one photo; returns the file written. Public for tests.</summary>
    public static string ExportOne(PhotoFile file, long seed, ExportRequest r, string folder, Func<string, Ai.AiMaskMap?>? ai = null)
    {
        var px = Renderer.Render(file.Path, file.Recipe, r.LongEdge, seed, ai);
        using var rgb16 = px.ToImage();
        var tiff = r.Format == "tiff";
        using var pixels = tiff ? rgb16.Copy() : rgb16.Colourspace(Enums.Interpretation.Srgb);
        using var out_ = r.Metadata ? WithMetadata(pixels, file.Path, r.Gps) : pixels.Copy();

        var target = FreeName(folder, Path.GetFileNameWithoutExtension(file.Path), tiff ? ".tif" : ".jpg");
        var keep = r.Metadata ? Enums.ForeignKeep.Exif | Enums.ForeignKeep.Icc : Enums.ForeignKeep.Icc;
        var tmp = target + ".part";
        if (tiff) out_.Tiffsave(tmp, compression: Enums.ForeignTiffCompression.Deflate, predictor: Enums.ForeignTiffPredictor.Horizontal, profile: "srgb", keep: keep);
        else out_.Jpegsave(tmp, q: r.Quality, optimizeCoding: true, profile: "srgb", keep: keep);
        File.Move(tmp, target);
        return target;
    }

    /// <summary>
    /// The source's EXIF on the rendered pixels. libvips rebuilds the EXIF block on save from the image's
    /// exif-* fields (dropping tags with no field), so every field is copied; then orientation is reset —
    /// the pixels are upright now — and the GPS IFD dropped unless wanted.
    /// </summary>
    internal static Image WithMetadata(Image pixels, string source, bool gps)
    {
        using var src = Image.NewFromFile(source, access: Enums.Access.Sequential);
        if (!src.Contains("exif-data")) return pixels.Copy();
        var fields = src.GetFields().Where(f => f.StartsWith("exif-", StringComparison.Ordinal)).ToList();
        return pixels.Mutate(m =>
        {
            foreach (var f in fields)
            {
                if (!gps && f.StartsWith("exif-ifd3-", StringComparison.Ordinal)) continue;
                m.Set(src.GetTypeOf(f), f, src.Get(f));
            }
            m.Set(GValue.GIntType, "orientation", 1);
        });
    }

    /// <summary>name.jpg, or name-2.jpg, name-3.jpg… — an export never overwrites anything.</summary>
    static string FreeName(string folder, string stem, string ext)
    {
        var path = Path.Combine(folder, stem + ext);
        for (var n = 2; File.Exists(path) || File.Exists(path + ".part"); n++) path = Path.Combine(folder, $"{stem}-{n}{ext}");
        return path;
    }
}
