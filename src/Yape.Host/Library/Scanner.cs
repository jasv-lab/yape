using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using Yape.Host.Hosting;

namespace Yape.Host.Library;

public sealed record ScanProgress(long FolderId, int Done, int Total);

/// <summary>
/// Brings the catalog in line with a folder on disk (docs/design.md §3), one folder at a time on a
/// background queue. Unchanged files (same size and modification time) cost a directory listing and
/// nothing else; new and changed ones get a fingerprint and their EXIF read. A file that moved or was
/// renamed — inside the folder or from another one in the library — keeps its catalog row (and so,
/// later, its ratings and edits): it's matched by fingerprint. A file that's gone is marked missing,
/// not deleted, so it can still be matched when it turns up somewhere else.
/// </summary>
public sealed class Scanner(Catalog catalog, LibraryStore store, Events events, Thumbnails thumbnails, Culling.Analyzer analyzer, ILogger<Scanner> log)
    : BackgroundService
{
    public static readonly string[] Extensions = [".jpg", ".jpeg", ".jpe", ".tif", ".tiff"];
    const int Batch = 200;

    readonly Channel<long> _queue = Channel.CreateUnbounded<long>();
    readonly ConcurrentDictionary<long, ScanProgress> _running = new();
    readonly ConcurrentDictionary<long, byte> _queued = new();

    public IReadOnlyCollection<ScanProgress> Running => _running.Values.ToList();

    public void Enqueue(long folderId)
    {
        // A folder already waiting doesn't need a second pass.
        if (_queued.TryAdd(folderId, 0)) _queue.Writer.TryWrite(folderId);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        // Catch up on whatever changed while yape was closed.
        foreach (var f in store.Folders()) Enqueue(f.Id);

        await foreach (var folderId in _queue.Reader.ReadAllAsync(ct))
        {
            _queued.TryRemove(folderId, out _);
            try
            {
                await Task.Run(() => Scan(folderId, ct), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                log.LogWarning(e, "Scan of folder {Folder} failed", folderId);
            }
            finally
            {
                _running.TryRemove(folderId, out _);
                events.Publish(new { type = "folders" });
            }
        }
    }

    sealed record Row(long Id, long Size, long Mtime, bool Missing);
    sealed record FileOnDisk(string Full, string Rel, long Size, long Mtime);

    /// <summary>One pass over a folder. Public for tests; runs on the caller's thread.</summary>
    public void Scan(long folderId, CancellationToken ct = default)
    {
        if (store.Folder(folderId) is not { } folder) return;
        if (!System.IO.Directory.Exists(folder.Path))
        {
            // Unplugged drive, renamed folder: keep everything (marked missing) until it's back or removed.
            using var c0 = catalog.Open();
            using var mark = c0.Command("UPDATE photos SET missing = 1 WHERE folder_id = $f", null, ("$f", folderId));
            mark.ExecuteNonQuery();
            events.Publish(new { type = "photos", folderId });
            return;
        }

        var files = Enumerate(folder.Path).ToList();
        var progress = new ScanProgress(folderId, 0, files.Count);
        _running[folderId] = progress;
        events.Publish(new { type = "scan", folderId, done = 0, total = files.Count });

        using var c = catalog.Open();
        var rows = new Dictionary<string, Row>(StringComparer.Ordinal);
        using (var cmd = c.Command("SELECT rel_path, id, size, mtime, missing FROM photos WHERE folder_id = $f", null, ("$f", folderId)))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                rows[r.GetString(0)] = new Row(r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4) != 0);

        var seen = new HashSet<long>();
        var fresh = new List<FileOnDisk>();
        var done = 0;
        var tx = c.BeginTransaction();

        void Step()
        {
            if (++done % Batch != 0) return;
            tx.Commit();
            tx.Dispose();
            tx = c.BeginTransaction();
            _running[folderId] = progress with { Done = done };
            events.Publish(new { type = "scan", folderId, done, total = files.Count });
            ct.ThrowIfCancellationRequested();
        }

        // Known paths first, so a rename can only claim rows nobody else turned out to own.
        foreach (var f in files)
        {
            if (!rows.TryGetValue(f.Rel, out var row))
            {
                fresh.Add(f);
                continue;
            }
            seen.Add(row.Id);
            if (row.Size == f.Size && row.Mtime == f.Mtime)
            {
                if (row.Missing) Exec(c, tx, "UPDATE photos SET missing = 0 WHERE id = $id", ("$id", row.Id));
            }
            else if (Describe(f) is { } d)
            {
                Update(c, tx, row.Id, folderId, f, d);
            }
            Step();
        }

        foreach (var f in fresh)
        {
            if (Describe(f) is not { } d)
            {
                Step();
                continue;
            }
            // Same content under another name: in this folder (renamed), or gone from anywhere (moved here).
            var match = FindByFingerprint(c, tx, d.Fingerprint, folderId, seen);
            if (match is { } id)
            {
                seen.Add(id);
                Update(c, tx, id, folderId, f, d);
            }
            else
            {
                var newId = Insert(c, tx, folderId, f, d);
                Culling.MarksStore.Seed(c, tx, newId, f.Full, d.Meta);
            }
            Step();
        }

        var gone = rows.Values.Where(r => !r.Missing && !seen.Contains(r.Id)).Select(r => r.Id).ToList();
        foreach (var id in gone) Exec(c, tx, "UPDATE photos SET missing = 1 WHERE id = $id", ("$id", id));
        Exec(c, tx, "UPDATE folders SET scanned_at = $now WHERE id = $f",
            ("$now", DateTime.UtcNow.ToString("O")), ("$f", folderId));
        tx.Commit();
        tx.Dispose();

        log.LogInformation("Scanned {Path}: {Files} files, {New} new or moved, {Gone} gone", folder.Path, files.Count, fresh.Count, gone.Count);
        events.Publish(new { type = "photos", folderId });
        thumbnails.Prefetch(store.Photos(folderId));
        analyzer.Kick();
    }

    static IEnumerable<FileOnDisk> Enumerate(string root)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
            MatchCasing = MatchCasing.CaseInsensitive,
        };
        foreach (var info in new DirectoryInfo(root).EnumerateFiles("*", options))
        {
            if (!Extensions.Contains(info.Extension, StringComparer.OrdinalIgnoreCase)) continue;
            var rel = Path.GetRelativePath(root, info.FullName).Replace(Path.DirectorySeparatorChar, '/');
            // Dot-folders (.thumbnails, .git…) aren't photos you took.
            if (rel.Split('/').SkipLast(1).Any(part => part.StartsWith('.'))) continue;
            yield return new FileOnDisk(info.FullName, rel, info.Length, new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds());
        }
    }

    sealed record Described(string Fingerprint, string Format, PhotoMetadata Meta);

    Described? Describe(FileOnDisk f)
    {
        try
        {
            var ext = Path.GetExtension(f.Full).ToLowerInvariant();
            return new Described(Fingerprint.Of(f.Full), ext.StartsWith(".tif") ? "tiff" : "jpeg", PhotoMetadata.Read(f.Full));
        }
        catch (IOException e)
        {
            // Locked or vanished mid-scan: the next scan gets it.
            log.LogInformation("Skipped {File}: {Message}", f.Full, e.Message);
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    static long? FindByFingerprint(SqliteConnection c, SqliteTransaction tx, string fingerprint, long folderId, HashSet<long> seen)
    {
        using var cmd = c.Command("""
            SELECT id, folder_id, missing FROM photos WHERE fingerprint = $fp
            ORDER BY (folder_id = $f) DESC, missing DESC
            """, tx, ("$fp", fingerprint), ("$f", folderId));
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var id = r.GetInt64(0);
            var sameFolder = r.GetInt64(1) == folderId;
            var missing = r.GetInt64(2) != 0;
            // In this folder: any row this scan hasn't claimed (it's been renamed). Elsewhere: only rows
            // already missing — a copy of a photo that still exists over there is a separate photo.
            if (sameFolder ? !seen.Contains(id) : missing) return id;
        }
        return null;
    }

    static long Insert(SqliteConnection c, SqliteTransaction tx, long folderId, FileOnDisk f, Described d)
    {
        using var cmd = c.Command("""
            INSERT INTO photos (folder_id, rel_path, size, mtime, fingerprint, format, width, height, orientation,
                                taken_at, camera, lens, iso, exposure, aperture, focal_length)
            VALUES ($f, $rel, $size, $mtime, $fp, $format, $w, $h, $o, $taken, $camera, $lens, $iso, $exp, $ap, $fl)
            RETURNING id
            """, tx, Params(folderId, f, d));
        return (long)cmd.ExecuteScalar()!;
    }

    static void Update(SqliteConnection c, SqliteTransaction tx, long id, long folderId, FileOnDisk f, Described d) =>
        Exec(c, tx, """
            UPDATE photos SET folder_id = $f, rel_path = $rel, size = $size, mtime = $mtime, fingerprint = $fp,
                format = $format, width = $w, height = $h, orientation = $o, taken_at = $taken, camera = $camera,
                lens = $lens, iso = $iso, exposure = $exp, aperture = $ap, focal_length = $fl, missing = 0
            WHERE id = $id
            """, [.. Params(folderId, f, d), ("$id", id)]);

    static (string, object?)[] Params(long folderId, FileOnDisk f, Described d) =>
    [
        ("$f", folderId), ("$rel", f.Rel), ("$size", f.Size), ("$mtime", f.Mtime), ("$fp", d.Fingerprint),
        ("$format", d.Format), ("$w", d.Meta.Width), ("$h", d.Meta.Height), ("$o", d.Meta.Orientation),
        ("$taken", d.Meta.TakenAt), ("$camera", d.Meta.Camera), ("$lens", d.Meta.Lens), ("$iso", d.Meta.Iso),
        ("$exp", d.Meta.Exposure), ("$ap", d.Meta.Aperture), ("$fl", d.Meta.FocalLength),
    ];

    static void Exec(SqliteConnection c, SqliteTransaction tx, string sql, params (string, object?)[] args)
    {
        using var cmd = c.Command(sql, tx, args);
        cmd.ExecuteNonQuery();
    }
}
