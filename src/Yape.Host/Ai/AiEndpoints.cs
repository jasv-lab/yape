using NetVips;
using Yape.Host.Develop;
using Yape.Host.Library;

namespace Yape.Host.Ai;

public static class AiEndpoints
{
    public static void MapAiEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/models", (ModelStore models) => models.Status());

        // Starts the download (the user said yes in the UI); progress arrives as `model` events.
        app.MapPost("/api/models/{id}/download", (string id, ModelStore models) =>
        {
            if (ModelStore.Get(id) is not { } m) return Results.NotFound();
            _ = models.DownloadAsync(m).ContinueWith(_ => { }, TaskScheduler.Default); // failures go out as events
            return Results.Ok(models.StatusOf(m));
        });

        // Makes sure a photo's AI mask of this kind exists before the UI adds it to the recipe (so the first
        // preview doesn't sit for seconds). 409 with the model when it needs downloading first.
        app.MapPost("/api/develop/{id:long}/masks/{kind}", async (long id, string kind, LibraryStore library, ModelStore models,
            AiMasks masks, CancellationToken ct) =>
        {
            if (!Mask.IsAi(kind) && kind != ModelStore.Depth) return Results.BadRequest(new { error = $"'{kind}' isn't an AI mask." });
            if (library.File(id) is not { } file) return Results.NotFound();
            if (masks.Has(file.Fingerprint, kind)) return Results.Ok(new { ready = true });
            var model = ModelStore.ForKind(kind);
            if (!ModelStore.IsReady(model)) return Results.Conflict(new { model = models.StatusOf(model) });
            var map = await Task.Run(() => masks.Get(file.Path, file.Fingerprint, kind), ct);
            return map is null ? Results.Problem("The mask couldn't be made.") : Results.Ok(new { ready = true });
        });

        // An AI mask as the UI's red tint (the browser can't compute those itself): the mask's strength over the
        // edited photo (turned, straightened, cropped as in `r`), `s` px on the long edge, as a red PNG with alpha.
        app.MapGet("/img/mask/{id:long}/{index:int}", async (long id, int index, string? r, int? s, LibraryStore library,
            AiMasks masks, HttpContext ctx) =>
        {
            if (library.File(id) is not { } file) return Results.NotFound();
            var recipe = Recipe.FromJson(r) ?? file.Recipe;
            if (recipe.Masks is not { } list || index < 0 || index >= list.Length || !list[index].Ai) return Results.NotFound();
            var mask = list[index];
            var png = await Task.Run(() =>
            {
                if (masks.Get(file.Path, file.Fingerprint, mask.Kind) is not { } map) return null;
                var (ow, oh) = recipe.OutputSize(file.Width ?? 1600, file.Height ?? 1067);
                var scale = Math.Min(1, Math.Clamp(s ?? 512, 64, 1024) / (double)Math.Max(ow, oh));
                var (w, h) = (Math.Max(1, (int)Math.Round(ow * scale)), Math.Max(1, (int)Math.Round(oh * scale)));
                var field = new Renderer.MaskField(mask, null!, w, h, recipe, map);
                var px = new byte[w * h * 4];
                Parallel.For(0, h, y =>
                {
                    for (var x = 0; x < w; x++)
                    {
                        var k = (y * w + x) * 4;
                        px[k] = 255;
                        px[k + 1] = 48;
                        px[k + 2] = 48;
                        px[k + 3] = (byte)(field.At(x, y) * 115);
                    }
                });
                using var img = Image.NewFromMemory(px, w, h, 4, Enums.BandFormat.Uchar);
                return img.PngsaveBuffer(compression: 1);
            }, ctx.RequestAborted);
            if (png is null) return Results.NotFound();
            ctx.Response.Headers.CacheControl = "private, max-age=31536000, immutable";
            return Results.File(png, "image/png");
        });
    }
}
