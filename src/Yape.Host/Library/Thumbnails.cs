using System.Collections.Concurrent;
using System.Threading.Channels;
using NetVips;
using Yape.Host.Hosting;

namespace Yape.Host.Library;

/// <summary>
/// Thumbnails (docs/design.md §3): 480 px for the grid, 1600 px for a quick full-window look, as sRGB
/// JPEGs on disk under %LocalAppData%\yape\cache\thumbs, keyed by the photo's fingerprint — a moved file
/// reuses its thumbnails, an edited one gets new ones. Made on demand (what's on screen first) and in
/// the background after a scan, so scrolling a folder you added a minute ago is instant.
/// </summary>
public sealed class Thumbnails : BackgroundService
{
    public static readonly int[] Sizes = [480, 1600];

    readonly LibraryStore _store;
    readonly Events _events;
    readonly ILogger<Thumbnails> _log;
    readonly string _dir;
    // On-demand renders get most of the cores; the background fill takes what's left.
    readonly SemaphoreSlim _slots = new(Math.Max(2, Environment.ProcessorCount - 1));
    readonly ConcurrentDictionary<string, Lazy<Task<string?>>> _inFlight = new();
    readonly Channel<Photo[]> _prefetch = Channel.CreateUnbounded<Photo[]>();

    static Thumbnails()
    {
        // libvips' operation cache would keep files open — on Windows that blocks renaming or deleting
        // a photo in Explorer while yape runs. Every thumbnail is of a different file anyway.
        Cache.Max = 0;
        Cache.MaxFiles = 0;
    }

    readonly Ai.AiMasks? _ai;

    public Thumbnails(LibraryStore store, Events events, ILogger<Thumbnails> log, string? cacheDir = null, Ai.AiMasks? ai = null)
    {
        _ai = ai;
        _store = store;
        _events = events;
        _log = log;
        _dir = Directory.CreateDirectory(Path.Combine(cacheDir ?? AppPaths.CacheDir, "thumbs")).FullName;
    }

    Func<string, Ai.AiMaskMap?>? AiFor(PhotoFile file) => _ai is null ? null : kind => _ai.Get(file.Path, file.Fingerprint, kind);

    public static int Fit(int requested) => Sizes.FirstOrDefault(s => s >= requested, Sizes[^1]);

    /// <summary>An edited photo's thumbnails are its own (the recipe's hash in the name), rendered through the recipe.</summary>
    string CachePath(string fingerprint, string recipeHash, object size) =>
        Path.Combine(_dir, fingerprint[..2], recipeHash.Length > 0 ? $"{fingerprint}-{recipeHash}-{size}.jpg" : $"{fingerprint}-{size}.jpg");

    /// <summary>The cached thumbnail's path, rendering it first if needed; null if the photo is gone or unreadable.</summary>
    public Task<string?> GetAsync(long photoId, int size, CancellationToken ct = default, bool original = false)
    {
        if (_store.File(photoId) is not { } file) return Task.FromResult<string?>(null);
        if (original) file = file with { Recipe = Develop.Recipe.Neutral };
        var target = CachePath(file.Fingerprint, file.Recipe.Hash, size);
        if (File.Exists(target)) return Task.FromResult<string?>(target);
        // Two requests for the same thumbnail (grid + prefetch) share one render.
        var lazy = _inFlight.GetOrAdd(target, t => new Lazy<Task<string?>>(() =>
            RenderToCacheAsync(file.Path, t, () => file.Recipe.IsNeutral
                ? Render(file.Path, size)
                : Develop.Renderer.Jpeg(Develop.Renderer.Render(file.Path, file.Recipe, size, photoId, AiFor(file)), 82))));
        return lazy.Value.WaitAsync(ct);
    }

    async Task<string?> RenderToCacheAsync(string source, string target, Func<byte[]> render)
    {
        await _slots.WaitAsync();
        try
        {
            return await Task.Run(() =>
            {
                try
                {
                    var bytes = render();
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    var tmp = target + ".tmp";
                    File.WriteAllBytes(tmp, bytes);
                    File.Move(tmp, target, overwrite: true);
                    return target;
                }
                catch (Exception e) when (e is VipsException or IOException or UnauthorizedAccessException)
                {
                    _log.LogInformation("No thumbnail for {File}: {Message}", source, e.Message);
                    return null;
                }
            });
        }
        finally
        {
            _slots.Release();
            _inFlight.TryRemove(target, out _);
        }
    }

    /// <summary>
    /// A JPEG at most <paramref name="size"/> px on the long edge, upright (EXIF orientation applied) and in
    /// sRGB. libvips' thumbnail shrinks JPEGs while decoding (1/2, 1/4, 1/8), so a 24 MP file is never
    /// decoded at full size. Color: the embedded ICC profile (Display P3, Adobe RGB, ProPhoto from a raw
    /// converter's TIFF) is converted to sRGB; untagged files are taken as sRGB. 16-bit and float TIFFs come
    /// out 8-bit.
    /// </summary>
    public static byte[] Render(string path, int size)
    {
        using var img = LoadSrgb8(path, size);
        return img.JpegsaveBuffer(q: 82, keep: Enums.ForeignKeep.None, optimizeCoding: true);
    }

    /// <summary>The photo upright, at most <paramref name="size"/> px, as 8-bit sRGB with 3 bands (see Render).</summary>
    public static Image LoadSrgb8(string path, int size)
    {
        var img = Image.Thumbnail(path, size, height: size, size: Enums.Size.Down,
            inputProfile: "srgb", outputProfile: "srgb", intent: Enums.Intent.Perceptual);
        // Transparency (a TIFF with alpha): over the neutral canvas gray.
        if (img.HasAlpha()) img = img.Flatten(background: [43, 43, 43]);
        if (img.Bands == 1) img = img.Colourspace(Enums.Interpretation.Srgb);
        if (img.Format != Enums.BandFormat.Uchar) img = img.Colourspace(Enums.Interpretation.Srgb).Cast(Enums.BandFormat.Uchar);
        return img;
    }

    /// <summary>
    /// The photo at full size for the loupe's 100 % view: a JPEG is served as it is (the web view applies
    /// its orientation and color profile itself); anything else (TIFF) is rendered once to a full-size sRGB
    /// JPEG and cached.
    /// </summary>
    public async Task<(string Path, string ContentType)?> GetFullAsync(long photoId, CancellationToken ct = default)
    {
        if (_store.File(photoId) is not { } file) return null;
        var ext = Path.GetExtension(file.Path).ToLowerInvariant();
        if (file.Recipe.IsNeutral && ext is ".jpg" or ".jpeg" or ".jpe") return (file.Path, "image/jpeg");
        // An edited photo (or a TIFF) at 100 %: rendered once at full size, the same way an export is.
        var target = CachePath(file.Fingerprint, file.Recipe.Hash, "full");
        if (!File.Exists(target))
        {
            var lazy = _inFlight.GetOrAdd(target, t => new Lazy<Task<string?>>(() => RenderToCacheAsync(file.Path, t, () =>
            {
                if (file.Recipe.IsNeutral)
                {
                    using var img = LoadSrgb8(file.Path, 100_000);
                    return img.JpegsaveBuffer(q: 92, keep: Enums.ForeignKeep.None, optimizeCoding: true);
                }
                return Develop.Renderer.Jpeg(Develop.Renderer.Render(file.Path, file.Recipe, 0, photoId, AiFor(file)), 92);
            })));
            if (await lazy.Value.WaitAsync(ct) is null) return null;
        }
        return (target, "image/jpeg");
    }

    /// <summary>Queues the grid-size thumbnails of these photos for the background fill.</summary>
    public void Prefetch(IEnumerable<Photo> photos) => _prefetch.Writer.TryWrite(photos.ToArray());

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await foreach (var batch in _prefetch.Reader.ReadAllAsync(ct))
        {
            var todo = batch.Where(p => !File.Exists(CachePath(p.Fingerprint, p.RecipeHash, Sizes[0]))).ToList();
            if (todo.Count == 0) continue;
            var done = 0;
            // Two at a time: the grid's own requests stay quick while this runs.
            await Parallel.ForEachAsync(todo, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = ct }, async (p, token) =>
            {
                await Foreground.YieldAsync(token);
                await GetAsync(p.Id, Sizes[0], token);
                var n = Interlocked.Increment(ref done);
                if (n % 25 == 0 || n == todo.Count) _events.Publish(new { type = "thumbs", done = n, total = todo.Count });
            });
        }
    }
}
