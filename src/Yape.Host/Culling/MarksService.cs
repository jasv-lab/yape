using Yape.Host.Hosting;

namespace Yape.Host.Culling;

/// <summary>
/// Changing marks, the one way for everyone — the UI and Claude alike: the catalog, then a `marks` event (every
/// open window updates), then the sidecars.
/// </summary>
public sealed class MarksService(MarksStore store, Sidecars sidecars, Events events)
{
    public (IReadOnlyList<PhotoMarks> Before, IReadOnlyList<PhotoMarks> After) Apply(IReadOnlyList<MarkChange> changes)
    {
        var (before, after) = store.Apply(changes);
        events.Publish(new { type = "marks", photos = after });
        sidecars.Enqueue(after.Select(m => m.Id));
        return (before, after);
    }

    /// <summary>Puts these exact marks back (an undo).</summary>
    public void Restore(IReadOnlyList<PhotoMarks> marks)
    {
        if (marks.Count == 0) return;
        Apply(marks.Select(m => new MarkChange([m.Id], m.Rating, m.Flag, m.Label ?? "")).ToList());
    }
}
