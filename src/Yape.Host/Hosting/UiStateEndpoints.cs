using System.Text.Json;

namespace Yape.Host.Hosting;

/// <summary>
/// The UI's layout preferences (sidebar, panels, theme, thumbnail size…) in ui-state.json. Server-side on
/// purpose: the desktop window gets a random port per launch, so the page's origin — and with it
/// localStorage — changes every start.
/// </summary>
public static class UiStateEndpoints
{
    const int MaxBytes = 1024 * 1024;
    static readonly Lock Gate = new();

    static string StateFile => Path.Combine(AppPaths.DataDir, "ui-state.json");

    public static void MapUiStateEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/ui-state", () =>
        {
            lock (Gate)
                return Results.Text(File.Exists(StateFile) ? File.ReadAllText(StateFile) : "{}", "application/json");
        });

        app.MapPut("/api/ui-state", async (HttpRequest request, CancellationToken ct) =>
        {
            if (request.ContentLength > MaxBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            using var reader = new StreamReader(request.Body);
            var body = await reader.ReadToEndAsync(ct);
            if (body.Length > MaxBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            try
            {
                using var _ = JsonDocument.Parse(body);
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { error = "Not JSON" });
            }
            // Atomic: a crash mid-write must not leave half a file.
            lock (Gate)
            {
                var tmp = StateFile + ".tmp";
                File.WriteAllText(tmp, body);
                File.Move(tmp, StateFile, overwrite: true);
            }
            return Results.NoContent();
        });
    }
}
