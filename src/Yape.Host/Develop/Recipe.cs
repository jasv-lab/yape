using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yape.Host.Develop;

/// <summary>
/// An edit (docs/design.md §6): a few numbers, never pixels. Every slider is 0 when untouched, so a
/// missing field, an old recipe and a new one all mean "neutral". Ranges are the sliders': exposure in EV
/// (−5…+5), the rest −100…+100 (sharpening and grain 0…100). The original file is never written; pixels
/// exist only in previews, thumbnails and exports.
/// </summary>
/// <summary>A crop, as fractions (0…1) of the frame after rotation and straightening.</summary>
public sealed record CropRect(double X, double Y, double W, double H);

/// <summary>
/// A local adjustment (docs/design.md §6, *Local adjustments*): where (a mask) and what (the color and tone
/// sliders, added to the global ones there). Coordinates are fractions of the frame after rotation and
/// straightening but before the crop — the frame `Crop` is expressed in — so re-cropping doesn't move a mask.
/// </summary>
public sealed record Mask
{
    public const string Linear = "linear", Radial = "radial";
    /// <summary>AI masks (Ai/AiMasks.cs): drawn by a model from the photo itself; invert a subject for the background.</summary>
    public const string Subject = "subject", Sky = "sky";
    public static bool IsAi(string? kind) => kind is Subject or Sky;

    [JsonIgnore]
    public bool Ai => IsAi(Kind);
    public const int Max = 16;

    public string Kind { get; init; } = Radial;
    /// <summary>Optional name shown in the Masks list ("sky", "face").</summary>
    public string? Name { get; init; }
    /// <summary>Linear: full effect on the (X1, Y1) side, fading to none at (X2, Y2).</summary>
    public double X1 { get; init; }
    public double Y1 { get; init; }
    public double X2 { get; init; }
    public double Y2 { get; init; }
    /// <summary>Radial: center, and radii as fractions of the frame's width (Rx) and height (Ry).</summary>
    public double Cx { get; init; }
    public double Cy { get; init; }
    public double Rx { get; init; }
    public double Ry { get; init; }
    /// <summary>Radial: turn of the ellipse, degrees clockwise.</summary>
    public double Rotation { get; init; }
    /// <summary>Radial: 0 = a hard edge, 100 = fading from the center out. Null = 50.</summary>
    public double? Feather { get; init; }
    /// <summary>The effect applies outside instead (a vignette around a subject).</summary>
    public bool Invert { get; init; }

    public double Exposure { get; init; }
    public double Contrast { get; init; }
    public double Highlights { get; init; }
    public double Shadows { get; init; }
    public double Whites { get; init; }
    public double Blacks { get; init; }
    public double Temp { get; init; }
    public double Tint { get; init; }
    public double Vibrance { get; init; }
    public double Saturation { get; init; }

    /// <summary>The sliders a mask has (global names, so the UI and Claude use one vocabulary).</summary>
    public static readonly string[] Sliders =
        ["exposure", "contrast", "highlights", "shadows", "whites", "blacks", "temp", "tint", "vibrance", "saturation"];

    [JsonIgnore]
    public bool HasEffect => Exposure != 0 || Contrast != 0 || Highlights != 0 || Shadows != 0 || Whites != 0 ||
                             Blacks != 0 || Temp != 0 || Tint != 0 || Vibrance != 0 || Saturation != 0;

    /// <summary>The global recipe with this mask's sliders added on top: what the photo looks like where the mask is full.</summary>
    public Recipe Over(Recipe global)
    {
        static double S(double a, double b) => Math.Clamp(a + b, -100, 100);
        return global with
        {
            Masks = null,
            Exposure = Math.Clamp(global.Exposure + Exposure, -5, 5),
            Contrast = S(global.Contrast, Contrast),
            Highlights = S(global.Highlights, Highlights),
            Shadows = S(global.Shadows, Shadows),
            Whites = S(global.Whites, Whites),
            Blacks = S(global.Blacks, Blacks),
            Temp = S(global.Temp, Temp),
            Tint = S(global.Tint, Tint),
            Vibrance = S(global.Vibrance, Vibrance),
            Saturation = S(global.Saturation, Saturation),
        };
    }

    public Mask Clamped()
    {
        static double C(double v, double lo, double hi) => double.IsFinite(v) ? Math.Round(Math.Clamp(v, lo, hi), 4) : 0;
        static double S(double v, double lo = -100, double hi = 100) => double.IsFinite(v) ? Math.Round(Math.Clamp(v, lo, hi), 2) : 0;
        var kind = Kind?.Trim().ToLowerInvariant();
        var linear = kind == Linear;
        var name = string.IsNullOrWhiteSpace(Name) ? null : Name.Trim()[..Math.Min(Name.Trim().Length, 60)];
        var m = IsAi(kind)
            ? new Mask { Kind = kind! }
            : linear
            ? new Mask { Kind = Linear, X1 = C(X1, -1, 2), Y1 = C(Y1, -1, 2), X2 = C(X2, -1, 2), Y2 = C(Y2, -1, 2) }
            : new Mask
            {
                Kind = Radial,
                Cx = C(Cx, -1, 2),
                Cy = C(Cy, -1, 2),
                Rx = C(Rx, 0.005, 3),
                Ry = C(Ry, 0.005, 3),
                Rotation = C(Rotation, -180, 180),
                Feather = Feather is { } f && f != 50 ? S(f, 0, 100) : null,
            };
        // A linear mask with both ends on one point has no direction: nudge the end down a little.
        if (linear && Math.Abs(m.X2 - m.X1) + Math.Abs(m.Y2 - m.Y1) < 1e-4) m = m with { Y2 = m.Y1 + 0.01 };
        return m with
        {
            Name = name,
            Invert = Invert,
            Exposure = S(Exposure, -5, 5),
            Contrast = S(Contrast),
            Highlights = S(Highlights),
            Shadows = S(Shadows),
            Whites = S(Whites),
            Blacks = S(Blacks),
            Temp = S(Temp),
            Tint = S(Tint),
            Vibrance = S(Vibrance),
            Saturation = S(Saturation),
        };
    }
}

public sealed record Recipe
{
    public int Version { get; init; } = 1;

    // Geometry, applied first: quarter turns, then straightening, then the crop.
    /// <summary>Quarter turns clockwise, 0–3.</summary>
    public int Rotate { get; init; }
    /// <summary>Straightening, degrees clockwise, −45…+45. The frame keeps its size; the crop must stay inside the turned photo.</summary>
    public double Angle { get; init; }
    public CropRect? Crop { get; init; }

    // Look (Develop/Looks): a styling step between the corrections (WB, exposure) and the fine-tuning sliders.
    public string? Look { get; init; }
    /// <summary>0–100 %; null = 100 (so a recipe that just picks a look stays short).</summary>
    public double? LookAmount { get; init; }

    // Light
    public double Exposure { get; init; }
    public double Contrast { get; init; }
    public double Highlights { get; init; }
    public double Shadows { get; init; }
    public double Whites { get; init; }
    public double Blacks { get; init; }
    /// <summary>HDR from this one photo (Develop/ToneMap.cs), 0–100: local tone compression.</summary>
    public double Hdr { get; init; }

    // Color
    public double Temp { get; init; }
    public double Tint { get; init; }
    public double Vibrance { get; init; }
    public double Saturation { get; init; }

    // Detail
    public double Clarity { get; init; }
    public double Sharpening { get; init; }

    // Effects
    public double Vignette { get; init; }
    public double Grain { get; init; }
    /// <summary>Background blur (Develop/LensBlur.cs), 0–100: a shallow depth of field from a depth model.</summary>
    public double Blur { get; init; }
    /// <summary>How much depth stays sharp around the focus, 0–100; null = 15.</summary>
    public double? BlurRange { get; init; }
    /// <summary>The point focused on, fractions of the frame before the crop (like masks); null = automatic (the subject).</summary>
    public double? FocusX { get; init; }
    public double? FocusY { get; init; }

    // Local adjustments, in order; null when there are none.
    public Mask[]? Masks { get; init; }

    /// <summary>Healed spots (Develop/Heal.cs), applied before any color work; null when there are none.</summary>
    public HealSpot[]? Heal { get; init; }

    public static readonly Recipe Neutral = new();

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
    };

    [JsonIgnore]
    public bool IsNeutral => this with { Version = 1 } == Neutral;

    // Equal when they'd serialize the same: records compare arrays (masks, heal spots) by reference otherwise.
    public bool Equals(Recipe? other) => other is not null && ToJson() == other.ToJson();
    public override int GetHashCode() => ToJson().GetHashCode();

    [JsonIgnore]
    public bool HasGeometry => Rotate != 0 || Angle != 0 || Crop is not null;

    /// <summary>Names the geometry alone: cropped proxies are cached by it, so color edits don't redo the crop.</summary>
    [JsonIgnore]
    public string GeometryKey => HasGeometry ? $"{Rotate}|{Angle}|{Crop?.X}|{Crop?.Y}|{Crop?.W}|{Crop?.H}" : "";

    /// <summary>The size of the result for a photo of w×h (as displayed): turned, then cropped.</summary>
    public (int W, int H) OutputSize(int w, int h)
    {
        if (Rotate % 2 == 1) (w, h) = (h, w);
        if (Crop is { } c) (w, h) = (Math.Max(1, (int)Math.Round(w * c.W)), Math.Max(1, (int)Math.Round(h * c.H)));
        return (w, h);
    }

    /// <summary>How much bigger the photo must be decoded for the crop to come out at a given size.</summary>
    public double DecodeFactor(int w, int h)
    {
        var (ow, oh) = OutputSize(w, h);
        return Math.Max(w, h) / (double)Math.Max(ow, oh);
    }

    /// <summary>Compact JSON: only the sliders that moved (and the version).</summary>
    public string ToJson() => JsonSerializer.Serialize(this with
    {
        Masks = Masks is { Length: > 0 } ? Masks : null,
        Heal = Heal is { Length: > 0 } ? Heal : null,
    }, Json);

    public static Recipe? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<Recipe>(json, Json)?.Clamped();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Short and stable: names the recipe in cache keys (an edited photo's thumbnails) and image URLs, so
    /// a changed edit is a new URL and nothing stale is ever served.
    /// </summary>
    [JsonIgnore]
    public string Hash => IsNeutral ? "" : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ToJson())), 0, 6).ToLowerInvariant();

    /// <summary>Inside the frame and at least 1 % of it; the whole frame is no crop at all.</summary>
    static CropRect? NormalizeCrop(CropRect? c)
    {
        if (c is null || !double.IsFinite(c.X + c.Y + c.W + c.H)) return null;
        var x = Math.Clamp(c.X, 0, 0.99);
        var y = Math.Clamp(c.Y, 0, 0.99);
        var w = Math.Clamp(c.W, 0.01, 1 - x);
        var h = Math.Clamp(c.H, 0.01, 1 - y);
        if (x < 1e-4 && y < 1e-4 && w > 0.9999 && h > 0.9999) return null;
        return new CropRect(Math.Round(x, 5), Math.Round(y, 5), Math.Round(w, 5), Math.Round(h, 5));
    }

    /// <summary>Within the sliders' ranges, whatever a client or an old sidecar sent.</summary>
    public Recipe Clamped()
    {
        static double C(double v, double lo, double hi) => double.IsFinite(v) ? Math.Round(Math.Clamp(v, lo, hi), 2) : 0;
        var look = string.IsNullOrWhiteSpace(Look) ? null : Look.Trim()[..Math.Min(Look.Trim().Length, 200)];
        return this with
        {
            Version = 1,
            Rotate = ((Rotate % 4) + 4) % 4,
            Angle = C(Angle, -45, 45),
            Crop = NormalizeCrop(Crop),
            Look = look,
            LookAmount = look is null || LookAmount is null || !double.IsFinite(LookAmount.Value) || LookAmount >= 100
                ? null
                : Math.Round(Math.Clamp(LookAmount.Value, 0, 100), 2),
            Exposure = C(Exposure, -5, 5),
            Contrast = C(Contrast, -100, 100),
            Highlights = C(Highlights, -100, 100),
            Shadows = C(Shadows, -100, 100),
            Whites = C(Whites, -100, 100),
            Blacks = C(Blacks, -100, 100),
            Hdr = C(Hdr, 0, 100),
            Temp = C(Temp, -100, 100),
            Tint = C(Tint, -100, 100),
            Vibrance = C(Vibrance, -100, 100),
            Saturation = C(Saturation, -100, 100),
            Clarity = C(Clarity, -100, 100),
            Sharpening = C(Sharpening, 0, 100),
            Vignette = C(Vignette, -100, 100),
            Grain = C(Grain, 0, 100),
            Blur = C(Blur, 0, 100),
            BlurRange = BlurRange is { } br && double.IsFinite(br) && Math.Abs(br - 15) > 1e-9 ? Math.Round(Math.Clamp(br, 0, 100), 2) : null,
            FocusX = FocusX is { } fx && FocusY is { } && double.IsFinite(fx) ? Math.Round(Math.Clamp(fx, 0, 1), 4) : null,
            FocusY = FocusY is { } fy && FocusX is { } && double.IsFinite(fy) ? Math.Round(Math.Clamp(fy, 0, 1), 4) : null,
            Masks = Masks is { Length: > 0 } ? Masks.Where(m => m is not null).Take(Mask.Max).Select(m => m.Clamped()).ToArray() : null,
            Heal = Heal is { Length: > 0 } ? Heal.Where(s => s is not null).Take(HealSpot.Max).Select(s => s.Clamped()).ToArray() : null,
        };
    }
}
