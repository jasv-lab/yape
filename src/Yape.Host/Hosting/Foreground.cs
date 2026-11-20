namespace Yape.Host.Hosting;

/// <summary>
/// Interactive work first: while you're dragging a slider (previews arriving every few frames), background
/// jobs — analysis, the thumbnail fill — wait between items instead of competing for the cores. Measured:
/// a startup scan running alongside turned 60 ms previews into 400 ms ones.
/// </summary>
public static class Foreground
{
    static long _last;

    /// <summary>Something interactive just happened (a preview request).</summary>
    public static void Touch() => Interlocked.Exchange(ref _last, Environment.TickCount64);

    /// <summary>Waits until nothing interactive has happened for a moment.</summary>
    public static async Task YieldAsync(CancellationToken ct)
    {
        const int quiet = 500;
        while (Environment.TickCount64 - Interlocked.Read(ref _last) < quiet)
            await Task.Delay(quiet, ct);
    }
}
