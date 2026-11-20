using System.Threading.Channels;
using NetVips;
using Yape.Host.Hosting;
using Yape.Host.Library;

namespace Yape.Host.Culling;

public sealed record Metrics(double Sharpness, double ClipHigh, double ClipLow, string DHash);

/// <summary>
/// Measures what culling hints and bursts need (docs/design.md §4), in the background after a scan, for every
/// photo whose content it hasn't measured yet (keyed by fingerprint, so an edited file is measured again):
/// <list type="bullet">
/// <item>sharpness — variance of the Laplacian on a 1024 px grayscale. Meaningless as an absolute number (a
/// foggy landscape is "soft" next to a brick wall), so it's only compared within a burst;</item>
/// <item>clipping — share of highlights blown to white (every channel ≥ 250: a saturated red sky with R at 255
/// isn't what a photographer calls blown) and of shadows crushed to black (luminance ≤ 5);</item>
/// <item>a difference hash (dHash, 64 bits) — near-identical frames differ in a few bits, which is what tells
/// a burst apart from two unrelated photos taken a second apart.</item>
/// </list>
/// </summary>
public sealed class Analyzer(Catalog catalog, Events events, ILogger<Analyzer> log) : BackgroundService
{
    public const int Size = 1024;
    /// <summary>Bumped when a measurement changes meaning: every photo gets measured again.</summary>
    public const int Version = 2;

    public static string Stamp(string fingerprint) => $"{fingerprint}:{Version}";

    readonly Channel<bool> _kick = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    /// <summary>There may be new photos to measure (after a scan).</summary>
    public void Kick() => _kick.Writer.TryWrite(true);

    public static Metrics Analyze(string path)
    {
        // Decoded once into memory (~3 MB at 1024 px): the measurements below each read the whole image, and
        // libvips' streaming JPEG decode can only be read top to bottom once.
        using var loaded = Thumbnails.LoadSrgb8(path, Size);
        using var rgb = loaded.CopyMemory();
        using var gray = rgb.Colourspace(Enums.Interpretation.Bw);

        using var f = gray.Cast(Enums.BandFormat.Float);
        using var kernel = Image.NewFromArray(new double[,] { { 0, 1, 0 }, { 1, -4, 1 }, { 0, 1, 0 } });
        using var laplacian = f.Conv(kernel, precision: Enums.Precision.Float);
        var sd = laplacian.Deviate();

        using var bright = rgb >= 250;
        using var white = bright.Bandbool(Enums.OperationBoolean.And);
        using var dark = gray <= 5;

        return new Metrics(Math.Round(sd * sd, 2), white.Avg() / 255, dark.Avg() / 255, DHash(gray));
    }

    /// <summary>9×8 grayscale; each bit says whether a pixel is brighter than its right neighbour.</summary>
    static string DHash(Image gray)
    {
        using var small = gray.ThumbnailImage(9, height: 8, size: Enums.Size.Force);
        var px = small.WriteToMemory<byte>();
        ulong bits = 0;
        for (var y = 0; y < 8; y++)
            for (var x = 0; x < 8; x++)
                if (px[y * 9 + x] > px[y * 9 + x + 1]) bits |= 1UL << (y * 8 + x);
        return bits.ToString("x16");
    }

    public static int Distance(string a, string b) =>
        System.Numerics.BitOperations.PopCount(Convert.ToUInt64(a, 16) ^ Convert.ToUInt64(b, 16));

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        Kick(); // whatever was left from the last run
        await foreach (var _ in _kick.Reader.ReadAllAsync(ct))
        {
            try
            {
                await RunAsync(ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning(e, "Analysis failed");
            }
        }
    }

    sealed record Todo(long Id, long FolderId, string Path, string Fingerprint);

    async Task RunAsync(CancellationToken ct)
    {
        var todo = new List<Todo>();
        using (var c = catalog.Open())
        using (var cmd = c.Command("""
            SELECT p.id, p.folder_id, f.path, p.rel_path, p.fingerprint FROM photos p JOIN folders f ON f.id = p.folder_id
            WHERE p.missing = 0 AND (p.analyzed IS NULL OR p.analyzed <> p.fingerprint || ':' || $v)
            ORDER BY p.taken_at
            """, null, ("$v", Version)))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                todo.Add(new Todo(r.GetInt64(0), r.GetInt64(1),
                    Path.Combine(r.GetString(2), r.GetString(3).Replace('/', Path.DirectorySeparatorChar)), r.GetString(4)));
        if (todo.Count == 0) return;

        var done = 0;
        var folders = new HashSet<long>();
        await Parallel.ForEachAsync(todo, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = ct }, async (t, token) =>
        {
            await Foreground.YieldAsync(token);
            try
            {
                var m = Analyze(t.Path);
                using var c = catalog.Open();
                using var cmd = c.Command("""
                    UPDATE photos SET sharpness = $s, clip_high = $hi, clip_low = $lo, dhash = $h, analyzed = $stamp
                    WHERE id = $id AND fingerprint = $fp
                    """, null, ("$s", m.Sharpness), ("$hi", m.ClipHigh), ("$lo", m.ClipLow), ("$h", m.DHash),
                    ("$fp", t.Fingerprint), ("$stamp", Stamp(t.Fingerprint)), ("$id", t.Id));
                cmd.ExecuteNonQuery();
                lock (folders) folders.Add(t.FolderId);
            }
            catch (Exception e) when (e is VipsException or IOException or UnauthorizedAccessException)
            {
                log.LogInformation("Couldn't analyze {File}: {Message}", t.Path, e.Message);
            }
            var n = Interlocked.Increment(ref done);
            if (n % 25 == 0 || n == todo.Count) events.Publish(new { type = "analysis", done = n, total = todo.Count });
        });
        // Hints and bursts changed: the grid re-reads these folders.
        foreach (var folderId in folders) events.Publish(new { type = "photos", folderId });
    }
}
