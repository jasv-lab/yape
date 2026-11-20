using Yape.Host.Hosting;
using Yape.Host.Library;

namespace Yape.Host.Culling;

public static class CullingEndpoints
{
    public sealed record MarksRequest(MarkChange[] Changes);
    public sealed record TrashRequest(long[] Ids);

    public static void MapCullingEndpoints(this IEndpointRouteBuilder app)
    {
        // Rate / flag / label any number of photos. Returns the marks before and after, so the UI can undo
        // by sending the "before" back as changes.
        app.MapPost("/api/marks", (MarksRequest req, MarksStore marks, Sidecars sidecars, Events events) =>
        {
            if (req.Changes is not { Length: > 0 }) return Results.BadRequest(new { error = "No changes." });
            if (req.Changes.Select(MarksStore.Validate).FirstOrDefault(e => e is not null) is { } error)
                return Results.BadRequest(new { error });
            var (before, after) = marks.Apply(req.Changes);
            events.Publish(new { type = "marks", photos = after });
            sidecars.Enqueue(after.Select(m => m.Id));
            return Results.Ok(new { before, after });
        });

        // "Delete rejected": to the Recycle Bin / Trash, with their sidecars. Only photos that really are
        // rejected, whatever ids the request lists.
        app.MapPost("/api/photos/trash-rejected", (TrashRequest req, LibraryStore store, MarksStore marks, Catalog catalog,
            Events events, ILogger<MarksStore> log) =>
        {
            var rejected = marks.Read(req.Ids ?? []).Where(m => m.Flag < 0).Select(m => m.Id).ToList();
            var trashed = new List<long>();
            var failed = new List<object>();
            foreach (var id in rejected)
            {
                if (store.File(id) is not { Path: var path }) continue;
                try
                {
                    Trash.Move(path);
                    var sidecar = Sidecars.PathFor(path);
                    if (File.Exists(sidecar)) Trash.Move(sidecar);
                    trashed.Add(id);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException)
                {
                    log.LogWarning("Couldn't move {File} to the trash: {Message}", path, e.Message);
                    failed.Add(new { id, name = Path.GetFileName(path), error = e.Message });
                }
            }
            var folders = new HashSet<long>();
            using (var c = catalog.Open())
                foreach (var id in trashed)
                {
                    using var q = c.Command("DELETE FROM photos WHERE id = $id RETURNING folder_id", null, ("$id", id));
                    if (q.ExecuteScalar() is long folderId) folders.Add(folderId);
                }
            foreach (var folderId in folders) events.Publish(new { type = "photos", folderId });
            events.Publish(new { type = "folders" });
            return Results.Ok(new { trashed = trashed.Count, failed });
        });

        // The loupe's 100 % view.
        app.MapGet("/img/full/{id:long}", async (long id, Thumbnails thumbs, HttpContext ctx) =>
        {
            if (await thumbs.GetFullAsync(id, ctx.RequestAborted) is not var (path, type)) return Results.NotFound();
            ctx.Response.Headers.CacheControl = "private, max-age=31536000, immutable";
            return Results.File(path, type);
        });
    }
}
