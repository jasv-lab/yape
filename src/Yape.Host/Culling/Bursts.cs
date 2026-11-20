using System.Globalization;
using Yape.Host.Library;

namespace Yape.Host.Culling;

/// <summary>A photo's place in a burst: Id is the burst's (its first frame's photo id).</summary>
public sealed record BurstInfo(long Id, int Size, int Index, bool Best);

/// <summary>
/// Bursts and hints (docs/design.md §4), worked out when the photo list is built — they depend on the
/// neighbours, not on the photo alone, so they aren't stored.
/// </summary>
public static class Bursts
{
    /// <summary>Frames this close in time can be one burst…</summary>
    public static readonly TimeSpan MaxGap = TimeSpan.FromSeconds(2);
    /// <summary>…if they also look alike: at most this many of the 64 dHash bits differ.</summary>
    public const int MaxDistance = 16;
    /// <summary>Soft: less than this share of the sharpest frame's sharpness in the same burst.</summary>
    public const double SoftRatio = 0.5;
    /// <summary>Clipped: more than this share of pixels blown to white (a small sun or a specular highlight is fine).</summary>
    public const double ClippedShare = 0.02;
    /// <summary>Dark: more than this share of pixels crushed to black.</summary>
    public const double DarkShare = 0.2;

    /// <summary>
    /// Returns the photos (in the same order) with Burst and Hints set. Expects them sorted by capture time.
    /// </summary>
    public static IReadOnlyList<PhotoView> Annotate(IReadOnlyList<Photo> photos)
    {
        var bursts = new List<List<int>>();
        List<int>? current = null;
        for (var i = 0; i < photos.Count; i++)
        {
            if (current is not null && SameBurst(photos[current[^1]], photos[i])) current.Add(i);
            else bursts.Add(current = [i]);
        }

        var views = new PhotoView[photos.Count];
        foreach (var members in bursts)
        {
            var size = members.Count;
            var maxSharp = members.Max(i => photos[i].Sharpness ?? 0);
            // The suggestion: the sharpest frame that isn't blown out (the first one before analysis).
            var best = members
                .OrderByDescending(i => Clipped(photos[i]) ? 0 : 1)
                .ThenByDescending(i => photos[i].Sharpness ?? 0)
                .ThenBy(i => i)
                .First();
            for (var k = 0; k < size; k++)
            {
                var p = photos[members[k]];
                var hints = new List<string>(2);
                if (size > 1 && maxSharp > 0 && p.Sharpness is { } s && s < maxSharp * SoftRatio) hints.Add("soft");
                if (Clipped(p)) hints.Add("clipped");
                if (p.ClipLow > DarkShare) hints.Add("dark");
                views[members[k]] = new PhotoView(p, size > 1 ? new BurstInfo(photos[members[0]].Id, size, k, members[k] == best) : null, hints);
            }
        }
        return views;
    }

    static bool Clipped(Photo p) => p.ClipHigh > ClippedShare;

    static bool SameBurst(Photo a, Photo b)
    {
        if (a.TakenAt is null || b.TakenAt is null || a.FolderId != b.FolderId || a.Camera != b.Camera) return false;
        if (!DateTime.TryParse(a.TakenAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var ta)
            || !DateTime.TryParse(b.TakenAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var tb)) return false;
        if ((tb - ta).Duration() > MaxGap) return false;
        // Not analyzed yet: time alone decides for now; the grid regroups once the hashes are in.
        return a.DHash is null || b.DHash is null || Analyzer.Distance(a.DHash, b.DHash) <= MaxDistance;
    }
}

/// <summary>A photo as the API returns it: the catalog row, its burst and its hints.</summary>
public sealed record PhotoView(Photo Photo, BurstInfo? Burst, IReadOnlyList<string> Hints);
