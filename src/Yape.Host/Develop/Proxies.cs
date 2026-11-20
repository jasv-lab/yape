namespace Yape.Host.Develop;

/// <summary>
/// Decoded working copies for live editing (docs/design.md §6 "Preview"): a photo is decoded once to a
/// 2560 px 16-bit proxy and kept, so moving a slider re-runs only the recipe, not the JPEG decode. A few
/// photos are kept (~26 MB each), most recently used first; keyed by fingerprint, so an edited file is
/// decoded afresh.
/// </summary>
public sealed class Proxies
{
    public const int Size = 2560;
    const int Keep = 3;
    const int KeepScaled = 6;

    readonly LinkedList<(string Key, Pixels Pixels)> _scaled = new();

    /// <summary>
    /// The proxy cropped and turned by a recipe's geometry (if any) and scaled to `size`, kept too: shrinking
    /// 4 MP with Lanczos — or straightening it — on every slider step cost more than the edit itself. A tight
    /// crop is cut from a bigger decode, so it isn't blurry.
    /// </summary>
    public async Task<Pixels> GetAsync(string path, string fingerprint, int size, Recipe? geometry = null)
    {
        var geo = geometry is { HasGeometry: true } ? geometry : null;
        var key = $"{fingerprint}:{geo?.GeometryKey}:{size}";
        lock (_lock)
            for (var n = _scaled.First; n is not null; n = n.Next)
                if (n.Value.Key == key)
                {
                    _scaled.Remove(n);
                    _scaled.AddFirst(n);
                    return n.Value.Pixels;
                }
        var source = await GetAsync(path, fingerprint);
        if (geo is not null)
        {
            var needed = (int)Math.Ceiling(size * geo.DecodeFactor(source.Width, source.Height));
            // Capped at 5120 px (~100 MB at 16 bits): sharp enough for a 4x crop on a large screen without hoarding memory.
            if (needed > source.LongEdge) source = await GetAsync(path, fingerprint, Math.Min(5120, (needed + 511) / 512 * 512), exact: true);
        }
        var src = source;
        var result = await Task.Run(() =>
        {
            var px = geo is null ? src : Renderer.Geometry(src, geo);
            return px.LongEdge > size ? Renderer.Scale(px, size) : px;
        });
        lock (_lock)
        {
            _scaled.AddFirst((key, result));
            while (_scaled.Count > KeepScaled) _scaled.RemoveLast();
        }
        return result;
    }

    readonly LinkedList<(string Key, Task<Pixels> Pixels)> _lru = new();
    readonly Lock _lock = new();

    public Task<Pixels> GetAsync(string path, string fingerprint) => GetAsync(path, fingerprint, Size, exact: true);

    /// <summary>The photo decoded at `decode` px on the long edge (at most its own size), kept for the next request.</summary>
    Task<Pixels> GetAsync(string path, string fingerprint, int decode, bool exact)
    {
        var key = $"{fingerprint}@{decode}";
        lock (_lock)
        {
            for (var n = _lru.First; n is not null; n = n.Next)
                if (n.Value.Key == key)
                {
                    _lru.Remove(n);
                    _lru.AddFirst(n);
                    return n.Value.Pixels;
                }
            var task = Task.Run(() => Renderer.Load(path, decode));
            _lru.AddFirst((key, task));
            while (_lru.Count > Keep) _lru.RemoveLast();
            // A failed decode isn't kept: the next request tries again.
            task.ContinueWith(_ =>
            {
                lock (_lock)
                    for (var n = _lru.First; n is not null; n = n.Next)
                        if (n.Value.Key == key && n.Value.Pixels == task)
                        {
                            _lru.Remove(n);
                            break;
                        }
            }, TaskContinuationOptions.OnlyOnFaulted);
            return task;
        }
    }
}
