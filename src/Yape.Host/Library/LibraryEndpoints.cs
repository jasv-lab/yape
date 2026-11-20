using System.Diagnostics;
using Yape.Host.Hosting;

namespace Yape.Host.Library;

public static class LibraryEndpoints
{
    public sealed record AddFolderRequest(string Path);

    public static void MapLibraryEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/folders", (LibraryStore store, Scanner scanner) =>
        {
            var running = scanner.Running.ToDictionary(s => s.FolderId);
            return store.Folders().Select(f => new
            {
                f.Id,
                f.Path,
                f.Name,
                f.PhotoCount,
                f.ScannedAt,
                dirs = store.Dirs(f.Id),
                scan =running.TryGetValue(f.Id, out var s) ? new { s.Done, s.Total } : null,
            });
        });

        // The native folder dialog (the desktop window's). Headless there is none: 409, and the UI asks
        // for a path instead.
        app.MapPost("/api/folders/pick", async (LibraryStore store, Scanner scanner, Events events) =>
        {
            if (!DesktopWindow.IsOpen) return Results.Conflict(new { error = "No window to show a folder dialog in." });
            var path = await DesktopWindow.PickFolderAsync("Add a folder of photos");
            return path is null ? Results.NoContent() : AddFolder(store, scanner, events, path);
        });

        app.MapPost("/api/folders", (AddFolderRequest req, LibraryStore store, Scanner scanner, Events events) =>
            AddFolder(store, scanner, events, req.Path));

        app.MapDelete("/api/folders/{id:long}", (long id, LibraryStore store, Events events) =>
        {
            if (!store.Remove(id)) return Results.NotFound();
            events.Publish(new { type = "folders" });
            return Results.NoContent();
        });

        app.MapPost("/api/folders/{id:long}/rescan", (long id, LibraryStore store, Scanner scanner) =>
        {
            if (store.Folder(id) is null) return Results.NotFound();
            scanner.Enqueue(id);
            return Results.Accepted();
        });

        // Opens the folder (or a sub-folder of it) in Explorer / the desktop's file manager.
        app.MapPost("/api/folders/{id:long}/reveal", (long id, string? dir, LibraryStore store) =>
        {
            if (store.Folder(id) is not { } folder) return Results.NotFound();
            var path = string.IsNullOrEmpty(dir) ? folder.Path : Path.GetFullPath(Path.Combine(folder.Path, dir));
            // Only inside the folder, whatever `dir` says.
            if (!path.StartsWith(folder.Path, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(path)) return Results.NotFound();
            Reveal(path);
            return Results.NoContent();
        });

        // Photos with their marks, burst and hints (Culling/Bursts.cs), flat for the grid.
        app.MapGet("/api/photos", (long? folderId, LibraryStore store) =>
            Culling.Bursts.Annotate(store.Photos(folderId)).Select(v => new
            {
                v.Photo.Id,
                v.Photo.FolderId,
                v.Photo.Dir,
                v.Photo.Name,
                v.Photo.Format,
                v.Photo.Width,
                v.Photo.Height,
                v.Photo.TakenAt,
                v.Photo.Camera,
                v.Photo.Lens,
                v.Photo.Iso,
                v.Photo.Exposure,
                v.Photo.Aperture,
                v.Photo.FocalLength,
                v.Photo.Fingerprint,
                v.Photo.Rating,
                v.Photo.Flag,
                v.Photo.Label,
                v.Photo.RecipeHash,
                OutWidth = v.Photo.OutputSize.W,
                OutHeight = v.Photo.OutputSize.H,
                v.Burst,
                v.Hints,
            }));

        // <img src> can't send the token header: /img takes it in the query (LocalSecurityMiddleware).
        // The URL carries the fingerprint (?v=), so the browser may cache it for good.
        // ?original=1: as shot, without the edit (before / after).
        app.MapGet("/img/thumb/{id:long}", async (long id, int? s, bool? original, Thumbnails thumbs, HttpContext ctx) =>
        {
            var file = await thumbs.GetAsync(id, Thumbnails.Fit(s ?? Thumbnails.Sizes[0]), ctx.RequestAborted, original == true);
            if (file is null) return Results.NotFound();
            ctx.Response.Headers.CacheControl = "private, max-age=31536000, immutable";
            return Results.File(file, "image/jpeg");
        });
    }

    static IResult AddFolder(LibraryStore store, Scanner scanner, Events events, string path)
    {
        var (folder, error) = store.Add(path);
        if (folder is null) return Results.BadRequest(new { error });
        scanner.Enqueue(folder.Id);
        events.Publish(new { type = "folders" });
        return Results.Ok(folder);
    }

    static void Reveal(string path)
    {
        var psi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("explorer.exe") { ArgumentList = { path } }
            : new ProcessStartInfo("xdg-open") { ArgumentList = { path } };
        psi.UseShellExecute = false;
        try
        {
            Process.Start(psi)?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // No file manager (a server, a container): nothing to open.
        }
    }
}
