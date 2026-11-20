using Yape.Host.Culling;
using Yape.Host.Develop;
using Yape.Host.Hosting;

namespace Yape.Host.Mcp;

public sealed record ClaudeChange(long Id, DateTime At, string Label, int Photos);

/// <summary>
/// What Claude changed, one entry per tool call, with what it replaced (docs/design.md §9): the window shows it
/// live (a `claude` event) and "Undo Claude's last change" puts the marks and edits back. Kept in memory for the
/// session — undo beyond that is what the sidecars and your own judgement are for.
/// </summary>
public sealed class ClaudeLog(MarksService marks, RecipeService recipes, Events events)
{
    const int Keep = 100;

    sealed record Entry(ClaudeChange Change, IReadOnlyList<PhotoMarks> Marks, IReadOnlyList<PhotoRecipe> Recipes);

    readonly LinkedList<Entry> _entries = new();
    readonly Lock _lock = new();
    long _next = 1;
    DateTime? _lastCall;

    /// <summary>Any tool call (reads too): the UI shows Claude as active for a moment.</summary>
    public void Touch(string tool)
    {
        lock (_lock) _lastCall = DateTime.UtcNow;
        events.Publish(new { type = "claude", tool, status = Status() });
    }

    public void Record(string label, int photos, IReadOnlyList<PhotoMarks>? beforeMarks = null, IReadOnlyList<PhotoRecipe>? beforeRecipes = null)
    {
        lock (_lock)
        {
            var change = new ClaudeChange(_next++, DateTime.UtcNow, label, photos);
            _entries.AddFirst(new Entry(change, beforeMarks ?? [], beforeRecipes ?? []));
            while (_entries.Count > Keep) _entries.RemoveLast();
        }
        events.Publish(new { type = "claude", status = Status(), touched = Touched() });
    }

    /// <summary>Puts back what Claude's most recent change replaced; null if there's nothing to undo.</summary>
    public ClaudeChange? UndoLast()
    {
        Entry? entry;
        lock (_lock)
        {
            entry = _entries.First?.Value;
            if (entry is null) return null;
            _entries.RemoveFirst();
        }
        marks.Restore(entry.Marks);
        if (entry.Recipes.Count > 0) recipes.Set(entry.Recipes);
        events.Publish(new { type = "claude", status = Status(), touched = Touched() });
        return entry.Change;
    }

    public object Status()
    {
        lock (_lock)
            return new
            {
                lastCall = _lastCall,
                changes = _entries.Select(e => e.Change).Take(20).ToList(),
                total = _entries.Count,
            };
    }

    /// <summary>
    /// Photo id → the id of Claude's latest change to it, for the grid's "touched by Claude" dot. Undone changes
    /// drop out. Only sent with writes and undos (not with every read), since a bulk change can name thousands.
    /// </summary>
    public Dictionary<long, long> Touched()
    {
        var touched = new Dictionary<long, long>();
        lock (_lock)
            foreach (var e in _entries) // newest first: the first change seen per photo is its latest
            {
                foreach (var m in e.Marks) touched.TryAdd(m.Id, e.Change.Id);
                foreach (var r in e.Recipes) touched.TryAdd(r.Id, e.Change.Id);
            }
        return touched;
    }
}
