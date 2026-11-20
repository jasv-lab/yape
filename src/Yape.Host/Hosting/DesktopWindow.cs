using Photino.NET;

namespace Yape.Host.Hosting;

public static class DesktopWindow
{
    static PhotinoWindow? _window;

    /// <summary>Closes the window as if the user did (restarting into an update); false when there's none.</summary>
    public static bool Close()
    {
        if (_window is not { } window) return false;
        window.Close();
        return true;
    }

    public static bool IsOpen => _window is not null;

    /// <summary>The OS's folder dialog, over the window; null when cancelled or there's no window.</summary>
    public static async Task<string?> PickFolderAsync(string title)
    {
        if (_window is not { } window) return null;
        var picked = await window.ShowOpenFolderAsync(title);
        return picked?.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p));
    }

    /// <summary>The window full screen (no title bar, taskbar hidden) or back; false when there's no window.</summary>
    public static bool SetFullScreen(bool on)
    {
        if (_window is not { } window) return false;
        window.FullScreen = on;
        return true;
    }

    public static void Run(string url)
    {
        var window = _window = new PhotinoWindow()
            // Photino logs every call, including Load(url) with the per-launch token in it.
            .SetLogVerbosity(0)
            .SetTitle("yape")
            // Title bar and taskbar; without it Windows shows the generic window icon. GTK takes the PNG.
            .SetIconFile(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "yape.ico" : "yape.png"))
            .SetUseOsDefaultSize(false)
            .SetSize(1440, 900)
            .SetResizable(true)
            .SetDevToolsEnabled(Environment.GetEnvironmentVariable("YAPE_DEV_URL") is not null)
            .Load(url);
        // First start: maximized (un-maximizing gives the centered default size).
        if (!WindowPlacement.Exists) window.Center().SetMaximized(true);
        // Where it was closed: restored once the native window exists, saved while it still does.
        window.RegisterWindowCreatedHandler((_, _) => WindowPlacement.Restore(window.WindowHandle));
        window.RegisterWindowClosingHandler((_, _) =>
        {
            WindowPlacement.Save(window.WindowHandle);
            return false; // don't cancel the close
        });

        window.WaitForClose();
        _window = null;
    }
}

public static class WindowEndpoints
{
    public sealed record FullScreenRequest(bool On);

    // The photo view's full screen: the desktop window itself. Headless there's none (409): the UI uses the
    // browser's own full screen instead.
    public static void MapWindowEndpoints(this IEndpointRouteBuilder app) =>
        app.MapPost("/api/window/fullscreen", (FullScreenRequest req) =>
            DesktopWindow.SetFullScreen(req.On) ? Results.NoContent() : Results.Conflict(new { error = "No window." }));
}
