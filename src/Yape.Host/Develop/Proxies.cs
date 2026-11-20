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
    const int Keep = 4;
    const int KeepScaled = 6;

    readonly LinkedList<(string Key, Pixels Pixels)> _scaled = new();

    /// <summary>
    /// The proxy at a smaller size (the stage's, or half of it while dragging), kept too: shrinking 4 MP
    /// with Lanczos on every slider step cost more than the edit itself.
    /// </summary>
    public async Task<Pixels> GetAsync(string path, string fingerprint, int size)
    {
        var full = await GetAsync(path, fingerprint);
        if (size >= full.LongEdge) return full;
        var key = $"{fingerprint}:{size}";
        lock (_lock)
            for (var n = _scaled.First; n is not null; n = n.Next)
                if (n.Value.Key == key)
                {
                    _scaled.Remove(n);
                    _scaled.AddFirst(n);
                    return n.Value.Pixels;
                }
        var scaled = await Task.Run(() =>
        {
            using var img = full.ToImage();
            using var small = img.Resize((double)size / full.LongEdge, kernel: NetVips.Enums.Kernel.Lanczos3);
            return Pixels.From(small);
        });
        lock (_lock)
        {
            _scaled.AddFirst((key, scaled));
            while (_scaled.Count > KeepScaled) _scaled.RemoveLast();
        }
        return scaled;
    }

    readonly LinkedList<(string Key, Task<Pixels> Pixels)> _lru = new();
    readonly Lock _lock = new();

    public Task<Pixels> GetAsync(string path, string fingerprint)
    {
        lock (_lock)
        {
            for (var n = _lru.First; n is not null; n = n.Next)
                if (n.Value.Key == fingerprint)
                {
                    _lru.Remove(n);
                    _lru.AddFirst(n);
                    return n.Value.Pixels;
                }
            var task = Task.Run(() => Renderer.Load(path, Size));
            _lru.AddFirst((fingerprint, task));
            while (_lru.Count > Keep) _lru.RemoveLast();
            // A failed decode isn't kept: the next request tries again.
            task.ContinueWith(_ =>
            {
                lock (_lock)
                    for (var n = _lru.First; n is not null; n = n.Next)
                        if (n.Value.Key == fingerprint && n.Value.Pixels == task)
                        {
                            _lru.Remove(n);
                            break;
                        }
            }, TaskContinuationOptions.OnlyOnFaulted);
            return task;
        }
    }
}
