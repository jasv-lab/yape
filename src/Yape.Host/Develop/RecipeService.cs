using Yape.Host.Culling;
using Yape.Host.Hosting;
using Yape.Host.Library;

namespace Yape.Host.Develop;

/// <summary>
/// Changing edits, the one way for everyone — the UI and Claude alike: the catalog, then a `recipes` event with
/// each photo's new hash and output size (every open window updates its thumbnails and shapes), then the sidecars.
/// </summary>
public sealed class RecipeService(DevelopStore store, LibraryStore library, Sidecars sidecars, Events events)
{
    /// <summary>Sets each photo's recipe; returns what they had before.</summary>
    public IReadOnlyList<PhotoRecipe> Set(IReadOnlyList<PhotoRecipe> items)
    {
        var clamped = items.Select(i => i with { Recipe = (i.Recipe ?? Recipe.Neutral).Clamped() }).ToArray();
        var before = store.Set(clamped);
        events.Publish(new
        {
            type = "recipes",
            photos = clamped.Select(i =>
            {
                var (w, h) = library.File(i.Id) is { Width: { } pw, Height: { } ph } ? i.Recipe.OutputSize(pw, ph) : (0, 0);
                return new { i.Id, hash = i.Recipe.Hash, outWidth = w, outHeight = h };
            }),
        });
        sidecars.Enqueue(clamped.Select(i => i.Id));
        return before;
    }
}
