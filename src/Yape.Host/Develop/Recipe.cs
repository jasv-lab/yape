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

    public static readonly Recipe Neutral = new();

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
    };

    [JsonIgnore]
    public bool IsNeutral => this with { Version = 1 } == Neutral;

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
    public string ToJson() => JsonSerializer.Serialize(this with { Version = Version }, Json);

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
            Temp = C(Temp, -100, 100),
            Tint = C(Tint, -100, 100),
            Vibrance = C(Vibrance, -100, 100),
            Saturation = C(Saturation, -100, 100),
            Clarity = C(Clarity, -100, 100),
            Sharpening = C(Sharpening, 0, 100),
            Vignette = C(Vignette, -100, 100),
            Grain = C(Grain, 0, 100),
        };
    }
}
