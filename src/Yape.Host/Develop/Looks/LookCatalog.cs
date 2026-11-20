using Yape.Host.Hosting;

namespace Yape.Host.Develop.Looks;

/// <summary>
/// The looks yape knows: the built-in ones (ours, parametric — named for what they do, not after film stocks
/// or camera makers' trademarks, docs/design.md §12a) and the `.cube` files in %AppData%\yape\looks, picked
/// up as you add them.
/// </summary>
public static class LookCatalog
{
    public static string Folder { get; set; } = Path.Combine(AppPaths.DataDir, "looks");

    static readonly Lock Gate = new();
    static Dictionary<string, (DateTime Mtime, ILook Look)> _imported = new(StringComparer.OrdinalIgnoreCase);
    static long _scanned;

    public static readonly ILook[] BuiltIn =
    [
        new ParametricLook
        {
            Id = "neg-natural",
            Name = "Natural Neg",
            Description = "Color negative: soft contrast, lifted blacks, kind to skin, quieter greens, warm highlights.",
            Master = new Curve((0, 0.03), (0.25, 0.27), (0.5, 0.51), (0.75, 0.74), (1, 0.97)),
            Red = new Curve((0, 0), (0.5, 0.515), (1, 1)),
            Blue = new Curve((0, 0), (0.5, 0.49), (1, 1)),
            Saturation = 0.92,
            Bands = [new(140, 45, Shift: -10, Saturation: 0.85), new(55, 35, Saturation: 0.95)],
            Highlights = new(75, 0.012),
        },
        new ParametricLook
        {
            Id = "slide-vivid",
            Name = "Vivid Slide",
            Description = "Slide film: deep blacks, strong contrast, saturated blues and greens.",
            Master = new Curve((0, 0), (0.2, 0.16), (0.5, 0.5), (0.8, 0.85), (1, 1)),
            Saturation = 1.28,
            Bands = [new(255, 50, Shift: -6, Saturation: 1.12), new(140, 45, Saturation: 1.15), new(25, 30, Saturation: 1.08)],
            Shadows = new(260, 0.008),
        },
        new ParametricLook
        {
            Id = "doc-muted",
            Name = "Muted Documentary",
            Description = "Reportage: firm shadows, restrained color, reds toward orange, blues toward cyan.",
            Master = new Curve((0, 0.01), (0.2, 0.17), (0.5, 0.5), (0.8, 0.81), (1, 0.98)),
            Saturation = 0.82,
            Bands = [new(25, 35, Shift: 8, Saturation: 0.85), new(255, 50, Shift: -15, Saturation: 0.8), new(140, 45, Shift: -8, Saturation: 0.8)],
            Shadows = new(200, 0.01),
        },
        new ParametricLook
        {
            Id = "matte-fade",
            Name = "Faded Matte",
            Description = "Lifted, milky blacks and soft highlights; cool shadows, warm lights.",
            Master = new Curve((0, 0.08), (0.3, 0.32), (0.7, 0.7), (1, 0.94)),
            Saturation = 0.85,
            Shadows = new(220, 0.02),
            Highlights = new(70, 0.02),
        },
        new ParametricLook
        {
            Id = "teal-orange",
            Name = "Teal & Orange",
            Description = "The blockbuster grade: warm skin and lights against teal shadows and skies.",
            Master = new Curve((0, 0.02), (0.25, 0.24), (0.75, 0.77), (1, 0.99)),
            Bands = [new(55, 40, Saturation: 1.15), new(230, 70, Shift: -25, Saturation: 1.05), new(140, 40, Shift: 20, Saturation: 0.8)],
            Shadows = new(200, 0.035),
            Highlights = new(60, 0.02),
        },
        new ParametricLook
        {
            Id = "print-warm",
            Name = "Warm Print",
            Description = "A warm darkroom print: golden midtones, gently rolled-off whites.",
            Master = new Curve((0, 0.02), (0.5, 0.52), (1, 0.98)),
            Red = new Curve((0, 0), (0.5, 0.53), (1, 1)),
            Blue = new Curve((0, 0), (0.5, 0.46), (1, 1)),
            Saturation = 0.95,
            Highlights = new(70, 0.015),
        },
        new ParametricLook
        {
            Id = "cool-morning",
            Name = "Cool Morning",
            Description = "Crisp and cool: blue-leaning midtones, a little fade, calmer color.",
            Master = new Curve((0, 0.03), (0.5, 0.5), (1, 0.97)),
            Red = new Curve((0, 0), (0.5, 0.48), (1, 1)),
            Blue = new Curve((0, 0), (0.5, 0.54), (1, 1)),
            Saturation = 0.88,
            Shadows = new(240, 0.015),
        },
        new ParametricLook
        {
            Id = "punchy",
            Name = "Punchy",
            Description = "More of everything: contrast and color for a quick social post.",
            Master = new Curve((0, 0), (0.25, 0.21), (0.75, 0.79), (1, 1)),
            Saturation = 1.15,
        },
        new ParametricLook
        {
            Id = "mono-classic",
            Name = "Mono 400",
            Group = "B&W",
            Description = "Classic black and white: panchromatic response, moderate contrast.",
            Mono = (0.3, 0.6, 0.1),
            Master = new Curve((0, 0), (0.25, 0.23), (0.75, 0.77), (1, 1)),
        },
        new ParametricLook
        {
            Id = "mono-contrast",
            Name = "Mono High Contrast",
            Group = "B&W",
            Description = "Hard black and white: deep blacks, bright whites, little in between.",
            Mono = (0.35, 0.55, 0.1),
            Master = new Curve((0, 0), (0.2, 0.12), (0.5, 0.5), (0.8, 0.88), (1, 1)),
        },
        new ParametricLook
        {
            Id = "mono-red",
            Name = "Mono Red Filter",
            Group = "B&W",
            Description = "Black and white through a red filter: dark, dramatic skies; light skin.",
            Mono = (0.65, 0.3, 0.05),
            Master = new Curve((0, 0), (0.25, 0.22), (0.75, 0.78), (1, 1)),
        },
        new ParametricLook
        {
            Id = "mono-sepia",
            Name = "Mono Soft Sepia",
            Group = "B&W",
            Description = "Soft, faded black and white with a warm sepia tone.",
            Mono = (0.3, 0.6, 0.1),
            Master = new Curve((0, 0.06), (0.5, 0.5), (1, 0.95)),
            Shadows = new(60, 0.015),
            Highlights = new(75, 0.025),
        },
    ];

    static readonly Dictionary<string, ILook> BuiltInById = BuiltIn.ToDictionary(l => l.Id);

    public static IReadOnlyList<ILook> All()
    {
        Refresh(force: true);
        lock (Gate)
            return [.. BuiltIn, .. _imported.Values.Select(v => v.Look).OrderBy(l => l.Name, StringComparer.OrdinalIgnoreCase)];
    }

    public static ILook? Get(string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        if (BuiltInById.TryGetValue(id, out var look)) return look;
        Refresh(force: false);
        lock (Gate)
            return _imported.TryGetValue(id, out var v) ? v.Look : null;
    }

    /// <summary>Re-reads the looks folder (at most every couple of seconds unless forced); unchanged files aren't parsed again.</summary>
    static void Refresh(bool force)
    {
        var now = Environment.TickCount64;
        if (!force && now - Interlocked.Read(ref _scanned) < 2000) return;
        Interlocked.Exchange(ref _scanned, now);
        if (!Directory.Exists(Folder)) return;
        var next = new Dictionary<string, (DateTime, ILook)>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(Folder, "*.cube"))
        {
            var id = "cube:" + Path.GetFileName(file);
            var mtime = File.GetLastWriteTimeUtc(file);
            lock (Gate)
                if (_imported.TryGetValue(id, out var known) && known.Mtime == mtime)
                {
                    next[id] = known;
                    continue;
                }
            try
            {
                next[id] = (mtime, CubeLook.Load(file));
            }
            catch (Exception e) when (e is FormatException or IOException or OverflowException)
            {
                // Not a usable LUT: left out of the list (the folder may hold readmes and such).
            }
        }
        lock (Gate)
            _imported = next;
    }
}
