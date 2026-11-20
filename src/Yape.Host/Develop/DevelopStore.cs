using Yape.Host.Library;

namespace Yape.Host.Develop;

public sealed record PhotoRecipe(long Id, Recipe Recipe);

/// <summary>Recipes in the catalog (photos.recipe; NULL = untouched).</summary>
public sealed class DevelopStore(Catalog catalog)
{
    public Recipe Get(long id) => GetMany([id]).FirstOrDefault()?.Recipe ?? Recipe.Neutral;

    public IReadOnlyList<PhotoRecipe> GetMany(IReadOnlyList<long> ids)
    {
        using var c = catalog.Open();
        var list = new List<PhotoRecipe>(ids.Count);
        foreach (var chunk in ids.Chunk(500))
        {
            var names = chunk.Select((_, i) => $"$i{i}").ToArray();
            using var cmd = c.Command($"SELECT id, recipe FROM photos WHERE id IN ({string.Join(",", names)})", null,
                chunk.Select((id, i) => (names[i], (object?)id)).ToArray());
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(new PhotoRecipe(r.GetInt64(0), Recipe.FromJson(r.GetStringOrNull(1)) ?? Recipe.Neutral));
        }
        return list;
    }

    /// <summary>Sets each photo's recipe; returns what they had before (for undo).</summary>
    public IReadOnlyList<PhotoRecipe> Set(IReadOnlyList<PhotoRecipe> recipes)
    {
        var before = GetMany(recipes.Select(r => r.Id).ToList());
        using var c = catalog.Open();
        using var tx = c.BeginTransaction();
        foreach (var (id, recipe) in recipes)
        {
            var clamped = recipe.Clamped();
            using var cmd = c.Command("UPDATE photos SET recipe = $r WHERE id = $id", tx,
                ("$r", clamped.IsNeutral ? null : clamped.ToJson()), ("$id", id));
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return before;
    }
}
