using System.Globalization;

namespace Yape.Host.Library;

public sealed record Folder(long Id, string Path, string Name, int PhotoCount, string? ScannedAt);

/// <summary>A sub-folder that holds photos ('' = the folder itself) and how many are directly in it.</summary>
public sealed record Dir(string Path, int Count);

/// <summary>One photo as the grid needs it. Dir is '/'-separated relative to its folder ('' at the top).</summary>
public sealed record Photo(
    long Id,
    long FolderId,
    string Dir,
    string Name,
    string Format,
    int? Width,
    int? Height,
    string? TakenAt,
    string? Camera,
    string? Lens,
    int? Iso,
    string? Exposure,
    double? Aperture,
    double? FocalLength,
    string Fingerprint,
    int Rating,
    int Flag,
    string? Label,
    double? Sharpness,
    double? ClipHigh,
    double? ClipLow,
    string? DHash,
    string? RecipeJson)
{
    /// <summary>The edit's hash ("" when untouched): in image URLs and thumbnail cache keys.</summary>
    public string RecipeHash => Develop.Recipe.FromJson(RecipeJson)?.Hash ?? "";

    /// <summary>The size the edit comes out at (quarter turns and crop applied).</summary>
    public (int? W, int? H) OutputSize => Width is { } w && Height is { } h && Develop.Recipe.FromJson(RecipeJson) is { } r
        ? r.OutputSize(w, h)
        : (Width, Height);
}

public sealed record PhotoFile(string Path, string Fingerprint, Develop.Recipe Recipe, int? Width = null, int? Height = null);

/// <summary>Folders and photos in the catalog. Never touches the files themselves.</summary>
public sealed class LibraryStore(Catalog catalog)
{
    static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public IReadOnlyList<Folder> Folders()
    {
        using var c = catalog.Open();
        using var cmd = c.Command("""
            SELECT f.id, f.path, f.scanned_at,
                   (SELECT count(*) FROM photos p WHERE p.folder_id = f.id AND p.missing = 0)
            FROM folders f ORDER BY f.path COLLATE NOCASE
            """);
        using var r = cmd.ExecuteReader();
        var list = new List<Folder>();
        while (r.Read())
            list.Add(new Folder(r.GetInt64(0), r.GetString(1), DisplayName(r.GetString(1)), r.GetInt32(3), r.GetStringOrNull(2)));
        return list;
    }

    public Folder? Folder(long id) => Folders().FirstOrDefault(f => f.Id == id);

    /// <summary>Sub-folders with photos, for the sidebar's tree; the UI adds up the counts per branch.</summary>
    public IReadOnlyList<Dir> Dirs(long folderId)
    {
        using var c = catalog.Open();
        using var cmd = c.Command("SELECT rel_path FROM photos WHERE folder_id = $f AND missing = 0", null, ("$f", folderId));
        using var r = cmd.ExecuteReader();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        while (r.Read())
        {
            var rel = r.GetString(0);
            var slash = rel.LastIndexOf('/');
            var dir = slash < 0 ? "" : rel[..slash];
            counts[dir] = counts.GetValueOrDefault(dir) + 1;
        }
        return counts.Select(kv => new Dir(kv.Key, kv.Value)).OrderBy(d => d.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Adds a folder (it's then scanned). Refuses one that is already in the library, inside one that is,
    /// or containing one — a photo belongs to exactly one folder, or its ratings would have two homes.
    /// </summary>
    public (Folder? Folder, string? Error) Add(string path)
    {
        string full;
        try
        {
            full = Normalize(path);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return (null, $"Not a valid path: {path}");
        }
        if (!System.IO.Directory.Exists(full)) return (null, $"Folder not found: {full}");

        foreach (var f in Folders())
        {
            if (string.Equals(f.Path, full, PathComparison)) return (f, null); // already there: fine, it's the same folder
            if (IsInside(full, f.Path)) return (null, $"Already in the library as part of {f.Path}.");
            if (IsInside(f.Path, full)) return (null, $"{f.Path} is already in the library — remove it first to add {full} as a whole.");
        }

        using var c = catalog.Open();
        using var cmd = c.Command(
            "INSERT INTO folders (path, added_at) VALUES ($path, $now) RETURNING id",
            null, ("$path", full), ("$now", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)));
        var id = (long)cmd.ExecuteScalar()!;
        return (new Folder(id, full, DisplayName(full), 0, null), null);
    }

    /// <summary>Forgets the folder and everything about its photos. The files stay where they are.</summary>
    public bool Remove(long id)
    {
        using var c = catalog.Open();
        using var cmd = c.Command("DELETE FROM folders WHERE id = $id", null, ("$id", id));
        return cmd.ExecuteNonQuery() > 0;
    }

    public IReadOnlyList<Photo> Photos(long? folderId)
    {
        using var c = catalog.Open();
        using var cmd = c.Command($"""
            SELECT id, folder_id, rel_path, format, width, height, taken_at, camera, lens, iso, exposure,
                   aperture, focal_length, fingerprint, rating, flag, label,
                   CASE WHEN analyzed = fingerprint || ':' || $v THEN sharpness END,
                   CASE WHEN analyzed = fingerprint || ':' || $v THEN clip_high END,
                   CASE WHEN analyzed = fingerprint || ':' || $v THEN clip_low END,
                   CASE WHEN analyzed = fingerprint || ':' || $v THEN dhash END,
                   recipe
            FROM photos
            WHERE missing = 0 {(folderId is null ? "" : "AND folder_id = $folder")}
            ORDER BY coalesce(taken_at, '9999'), rel_path COLLATE NOCASE
            """, null, ("$folder", folderId), ("$v", Culling.Analyzer.Version));
        using var r = cmd.ExecuteReader();
        var list = new List<Photo>();
        while (r.Read())
        {
            var rel = r.GetString(2);
            var slash = rel.LastIndexOf('/');
            list.Add(new Photo(
                r.GetInt64(0), r.GetInt64(1),
                slash < 0 ? "" : rel[..slash], slash < 0 ? rel : rel[(slash + 1)..],
                r.GetString(3), r.GetIntOrNull(4), r.GetIntOrNull(5), r.GetStringOrNull(6), r.GetStringOrNull(7),
                r.GetStringOrNull(8), r.GetIntOrNull(9), r.GetStringOrNull(10), r.GetDoubleOrNull(11),
                r.GetDoubleOrNull(12), r.GetString(13), r.GetInt32(14), r.GetInt32(15), r.GetStringOrNull(16),
                r.GetDoubleOrNull(17), r.GetDoubleOrNull(18), r.GetDoubleOrNull(19), r.GetStringOrNull(20),
                r.GetStringOrNull(21)));
        }
        return list;
    }

    /// <summary>Where a photo's file is, its fingerprint (the thumbnail cache key) and its edit.</summary>
    public PhotoFile? File(long photoId)
    {
        using var c = catalog.Open();
        using var cmd = c.Command("""
            SELECT f.path, p.rel_path, p.fingerprint, p.recipe, p.width, p.height FROM photos p JOIN folders f ON f.id = p.folder_id
            WHERE p.id = $id AND p.missing = 0
            """, null, ("$id", photoId));
        using var r = cmd.ExecuteReader();
        return r.Read()
            ? new PhotoFile(Path.Combine(r.GetString(0), r.GetString(1).Replace('/', Path.DirectorySeparatorChar)), r.GetString(2),
                Develop.Recipe.FromJson(r.GetStringOrNull(3)) ?? Develop.Recipe.Neutral, r.GetIntOrNull(4), r.GetIntOrNull(5))
            : null;
    }

    static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim().Trim('"')));

    static bool IsInside(string path, string parent) =>
        path.StartsWith(Path.TrimEndingDirectorySeparator(parent) + Path.DirectorySeparatorChar, PathComparison);

    static string DisplayName(string path) => Path.GetFileName(path) is { Length: > 0 } name ? name : path;
}
