using System.Diagnostics;
using System.Text.Json;
using NetVips;
using Yape.Host.Culling;
using Yape.Host.Hosting;
using Yape.Host.Library;

namespace Yape.Host.Develop;

public static class DevelopEndpoints
{
    public sealed record PreviewRequest(Recipe? Recipe, int Size);
    public sealed record RecipesRequest(PhotoRecipe[] Items);
    /// <summary>SkipSubject: "Find specks" leaves the AI subject alone (when its model is there).</summary>
    public sealed record HealRequest(Recipe? Recipe, HealSpot[]? Spots, double Sensitivity = 50, bool SkipSubject = true);

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void MapDevelopEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/develop/{id:long}/recipe", (long id, DevelopStore store) => store.Get(id));

        // One endpoint for one photo, a paste onto many and an undo: each item is a photo and its new
        // recipe. Answers with the recipes before, which is what an undo sends back.
        app.MapPut("/api/develop/recipes", (RecipesRequest req, RecipeService recipes) =>
        {
            if (req.Items is not { Length: > 0 }) return Results.BadRequest(new { error = "No photos." });
            return Results.Ok(new { before = recipes.Set(req.Items) });
        });

        // A live preview of a recipe that isn't saved yet: the photo at `size` px (the stage's size; smaller
        // while a slider is dragged), and its histogram in a header so it arrives with the pixels.
        app.MapPost("/api/develop/{id:long}/preview", async (long id, PreviewRequest req, LibraryStore library, Proxies proxies,
            Ai.AiMasks aiMasks, HttpContext ctx) =>
        {
            if (library.File(id) is not { } file) return Results.NotFound();
            Foreground.Touch();
            // Sizes snap to 64 px steps, so a window being resized doesn't fill the cache with near-duplicates.
            var size = Math.Clamp((req.Size + 63) / 64 * 64, 256, Proxies.Size);
            var recipeIn = (req.Recipe ?? Recipe.Neutral).Clamped();
            // The crop and straightening come with the (cached) proxy; the render does color only.
            var src = await proxies.GetAsync(file.Path, file.Fingerprint, size, recipeIn);
            ctx.RequestAborted.ThrowIfCancellationRequested();
            var (jpeg, histogram, timing) = await Task.Run(() =>
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var gc0 = GC.CollectionCount(0);
                var gc2 = GC.CollectionCount(2);
                var parts = new List<(string, double)>();
                var px = Renderer.Apply(src, recipeIn, id, parts, geometry: false, ai: k => aiMasks.Get(file.Path, file.Fingerprint, k));
                var tRender = sw.Elapsed.TotalMilliseconds;
                var bytes = Renderer.Jpeg(px, 85, optimize: false);
                var tJpeg = sw.Elapsed.TotalMilliseconds;
                var hist = Renderer.Histogram(px);
                var tHist = sw.Elapsed.TotalMilliseconds;
                var steps = string.Join(", ", parts.Select((p, i) => $"{p.Item1};dur={p.Item2 - (i > 0 ? parts[i - 1].Item2 : 0):0.0}"));
                return (bytes, hist, $"{steps}, render;dur={tRender:0.0}, jpeg;dur={tJpeg - tRender:0.0}, histogram;dur={tHist - tJpeg:0.0}, gc;desc=\"gen0 {GC.CollectionCount(0) - gc0} gen2 {GC.CollectionCount(2) - gc2}\"");
            }, ctx.RequestAborted);
            // Where the time goes, for the browser's dev tools.
            ctx.Response.Headers["Server-Timing"] = timing;
            ctx.Response.Headers["X-Yape-Histogram"] = JsonSerializer.Serialize(histogram, Json);
            ctx.Response.Headers.CacheControl = "no-store";
            return Results.File(jpeg, "image/jpeg");
        });

        // Spot heal (Develop/Heal.cs): sources picked for new spots, so what's saved renders the same at every size…
        app.MapPost("/api/develop/{id:long}/heal/sources", async (long id, HealRequest req, LibraryStore library, Proxies proxies) =>
        {
            if (library.File(id) is not { } file) return Results.NotFound();
            Foreground.Touch();
            var recipe = (req.Recipe ?? Recipe.Neutral).Clamped();
            var spots = (req.Spots ?? []).Where(s => s is not null).Take(HealSpot.Max).Select(s => s.Clamped()).ToArray();
            var px = await proxies.GetAsync(file.Path, file.Fingerprint, Proxies.Size, recipe);
            return Results.Ok(new { spots = await Task.Run(() => Heal.Resolve(px, recipe, spots, recipe.Heal)) });
        });

        // …and specks found in what the crop keeps, proposed (not saved: the UI adds them when they're accepted) —
        // off the subject unless asked otherwise. Without the subject model there's no mask and nothing is skipped.
        app.MapPost("/api/develop/{id:long}/heal/detect", async (long id, HealRequest req, LibraryStore library, Proxies proxies,
            Ai.AiMasks aiMasks, CancellationToken ct) =>
        {
            if (library.File(id) is not { } file) return Results.NotFound();
            Foreground.Touch();
            var recipe = (req.Recipe ?? Recipe.Neutral).Clamped();
            var px = await proxies.GetAsync(file.Path, file.Fingerprint, Proxies.Size, recipe);
            var found = await Task.Run(() =>
            {
                var subject = req.SkipSubject ? aiMasks.Get(file.Path, file.Fingerprint, Mask.Subject) : null;
                return (Proposal: Heal.Propose(px, recipe, req.Sensitivity, subject is null ? null : subject.Sample), Masked: subject is not null);
            }, ct);
            return Results.Ok(new { spots = found.Proposal.Spots, onSubject = found.Proposal.OnSubject, subjectMasked = found.Masked });
        });

        app.MapPost("/api/develop/{id:long}/auto", async (long id, LibraryStore library, Proxies proxies) =>
        {
            if (library.File(id) is not { } file) return Results.NotFound();
            // Auto looks at what the crop keeps.
            var proxy = await proxies.GetAsync(file.Path, file.Fingerprint, 1024, file.Recipe);
            return Results.Ok(await Task.Run(() => AutoTone.Suggest(proxy)));
        });

        app.MapGet("/api/looks", () => Looks.LookCatalog.All().Select(l => new { l.Id, l.Name, l.Group, l.Description }));

        // A look picker tile: the photo with its edit, through this look at full strength ("none": without one).
        // Small and quick (the proxy shrunk once and kept); everything it depends on is in the URL, so the
        // browser may keep it.
        app.MapGet("/img/look/{id:long}/{look}", async (long id, string look, int? s, string? r, LibraryStore library, Proxies proxies,
            Ai.AiMasks aiMasks, HttpContext ctx) =>
        {
            if (library.File(id) is not { } file) return Results.NotFound();
            var size = Math.Clamp(((s ?? 192) + 63) / 64 * 64, 64, 512);
            // ?r=: the recipe being edited (maybe not saved yet), so the tiles match the big photo.
            var basis = Recipe.FromJson(r) ?? file.Recipe;
            var recipe = (basis with { Look = look == "none" ? null : look, LookAmount = null }).Clamped();
            var src = await proxies.GetAsync(file.Path, file.Fingerprint, size, recipe);
            var jpeg = await Task.Run(() => Renderer.Jpeg(Renderer.Apply(src, recipe, id, geometry: false,
                ai: k => aiMasks.Get(file.Path, file.Fingerprint, k)), 80, optimize: false), ctx.RequestAborted);
            ctx.Response.Headers.CacheControl = "private, max-age=31536000, immutable";
            return Results.File(jpeg, "image/jpeg");
        });

        // Opens the folder imported looks (.cube files) go in, creating it first.
        app.MapPost("/api/looks/reveal", () =>
        {
            Directory.CreateDirectory(Looks.LookCatalog.Folder);
            var psi = OperatingSystem.IsWindows()
                ? new ProcessStartInfo("explorer.exe") { ArgumentList = { Looks.LookCatalog.Folder } }
                : new ProcessStartInfo("xdg-open") { ArgumentList = { Looks.LookCatalog.Folder } };
            try
            {
                Process.Start(psi)?.Dispose();
            }
            catch (System.ComponentModel.Win32Exception)
            {
            }
            return Results.NoContent();
        });

        app.MapGet("/api/export/settings", (Exporter exporter) => new { folder = exporter.LastFolder });

        app.MapPost("/api/export/pick-folder", async (Exporter exporter) =>
        {
            if (!DesktopWindow.IsOpen) return Results.Conflict(new { error = "No window to show a folder dialog in." });
            var path = await DesktopWindow.PickFolderAsync("Export to…");
            return path is null ? Results.NoContent() : Results.Ok(new { folder = path });
        });

        app.MapPost("/api/export", (ExportRequest req, Exporter exporter) =>
        {
            if (exporter.Validate(req) is { } error) return Results.BadRequest(new { error });
            return Results.Accepted(value: new { folder = exporter.Enqueue(req) });
        });

        // "Show in folder" after an export: only ever the export folder, whatever a client asks.
        app.MapPost("/api/export/reveal", (Exporter exporter) =>
        {
            if (!Directory.Exists(exporter.LastFolder)) return Results.NotFound();
            var psi = OperatingSystem.IsWindows()
                ? new ProcessStartInfo("explorer.exe") { ArgumentList = { exporter.LastFolder } }
                : new ProcessStartInfo("xdg-open") { ArgumentList = { exporter.LastFolder } };
            try
            {
                Process.Start(psi)?.Dispose();
            }
            catch (System.ComponentModel.Win32Exception)
            {
            }
            return Results.NoContent();
        });
    }
}
