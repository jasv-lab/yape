using Yape.Host.Library;

namespace Yape.Host.Culling;

/// <summary>A change to the marks of some photos; null = leave as it is. Label "" clears it.</summary>
public sealed record MarkChange(long[] Ids, int? Rating, int? Flag, string? Label);

public sealed record PhotoMarks(long Id, int Rating, int Flag, string? Label);

/// <summary>Ratings, pick/reject flags and color labels in the catalog.</summary>
public sealed class MarksStore(Catalog catalog)
{
    /// <summary>Lightroom's label names, which is what other tools read from xmp:Label.</summary>
    public static readonly string[] Labels = ["Red", "Yellow", "Green", "Blue", "Purple"];

    public static string? NormalizeLabel(string? label) =>
        string.IsNullOrWhiteSpace(label) ? null : Labels.FirstOrDefault(l => l.Equals(label.Trim(), StringComparison.OrdinalIgnoreCase));

    public static string? Validate(MarkChange change)
    {
        if (change.Ids is not { Length: > 0 }) return "No photos given.";
        if (change.Rating is < 0 or > 5) return "Rating is 0–5.";
        if (change.Flag is < -1 or > 1) return "Flag is 1 (pick), 0 (none) or -1 (reject).";
        if (change.Label is { Length: > 0 } l && NormalizeLabel(l) is null) return $"Label is one of {string.Join(", ", Labels)}.";
        return null;
    }

    /// <summary>Applies the changes in one transaction; returns each touched photo's marks before and after.</summary>
    public (IReadOnlyList<PhotoMarks> Before, IReadOnlyList<PhotoMarks> After) Apply(IReadOnlyList<MarkChange> changes)
    {
        using var c = catalog.Open();
        using var tx = c.BeginTransaction();
        var ids = changes.SelectMany(ch => ch.Ids).Distinct().ToArray();
        var before = Read(c, tx, ids);
        foreach (var ch in changes)
            foreach (var id in ch.Ids)
            {
                using var cmd = c.Command("""
                    UPDATE photos SET
                        rating = coalesce($rating, rating),
                        flag   = coalesce($flag, flag),
                        label  = CASE WHEN $setLabel THEN $label ELSE label END
                    WHERE id = $id
                    """, tx, ("$rating", ch.Rating), ("$flag", ch.Flag), ("$setLabel", ch.Label is not null),
                    ("$label", NormalizeLabel(ch.Label)), ("$id", id));
                cmd.ExecuteNonQuery();
            }
        var after = Read(c, tx, ids);
        tx.Commit();
        return (before, after);
    }

    public IReadOnlyList<PhotoMarks> Read(IReadOnlyList<long> ids)
    {
        using var c = catalog.Open();
        return Read(c, null, ids);
    }

    static IReadOnlyList<PhotoMarks> Read(Microsoft.Data.Sqlite.SqliteConnection c, Microsoft.Data.Sqlite.SqliteTransaction? tx, IReadOnlyList<long> ids)
    {
        var list = new List<PhotoMarks>(ids.Count);
        foreach (var chunk in ids.Chunk(500))
        {
            var names = chunk.Select((_, i) => $"$i{i}").ToArray();
            using var cmd = c.Command($"SELECT id, rating, flag, label FROM photos WHERE id IN ({string.Join(",", names)})", tx,
                chunk.Select((id, i) => (names[i], (object?)id)).ToArray());
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(new PhotoMarks(r.GetInt64(0), r.GetInt32(1), r.GetInt32(2), r.GetStringOrNull(3)));
        }
        return list;
    }

    /// <summary>
    /// Seeds a newly found photo's marks from what another tool left: its sidecar, else XMP inside the file.
    /// Only for photos yape hasn't seen before — after that the catalog is the working copy.
    /// </summary>
    public static void Seed(Microsoft.Data.Sqlite.SqliteConnection c, Microsoft.Data.Sqlite.SqliteTransaction tx, long id, string path, PhotoMetadata meta)
    {
        var marks = Sidecars.Read(Sidecars.PathFor(path))
            ?? (meta.XmpRating is not null || meta.XmpLabel is not null
                ? new Marks(Math.Clamp(meta.XmpRating ?? 0, 0, 5), meta.XmpRating < 0 ? -1 : 0, NormalizeLabel(meta.XmpLabel))
                : null);
        if (marks is null or { Rating: 0, Flag: 0, Label: null, Recipe: null }) return;
        using var cmd = c.Command("UPDATE photos SET rating = $r, flag = $f, label = $l, recipe = $recipe WHERE id = $id", tx,
            ("$r", marks.Rating), ("$f", marks.Flag), ("$l", marks.Label), ("$recipe", marks.Recipe), ("$id", id));
        cmd.ExecuteNonQuery();
    }
}
