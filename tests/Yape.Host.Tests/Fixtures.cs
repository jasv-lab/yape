using NetVips;

namespace Yape.Host.Tests;

/// <summary>Test photos made on the fly with libvips — no binary fixtures in the repo.</summary>
public sealed class TempDir : IDisposable
{
    public string Path { get; } = Directory.CreateDirectory(
        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "yape-tests", Guid.NewGuid().ToString("n"))).FullName;

    public string File(string rel) => System.IO.Path.Combine(Path, rel.Replace('/', System.IO.Path.DirectorySeparatorChar));

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

public static class Fixtures
{
    /// <summary>A gradient JPEG; <paramref name="seed"/> changes the content (and so the fingerprint).</summary>
    public static string Jpeg(string path, int width = 600, int height = 400, int orientation = 1, string? takenAt = null,
        int seed = 0, string? exposure = null, string? fNumber = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var x = Image.Xyz(width, height);
        using var bands = x[0] * (255.0 / width) + seed % 256;
        using var g = x[1] * (255.0 / height);
        using var rgb = bands.Bandjoin(g, bands * 0 + 128 + seed % 100).Cast(Enums.BandFormat.Uchar);
        using var srgb = rgb.Copy(interpretation: Enums.Interpretation.Srgb);
        // libvips writes these into the file's EXIF block on save.
        using var tagged = srgb.Mutate(m =>
        {
            m.Set(GValue.GIntType, "orientation", orientation);
            if (takenAt is not null)
                m.Set(GValue.GStrType, "exif-ifd2-DateTimeOriginal", $"{takenAt} ({takenAt}, ASCII, 20 components, 20 bytes)");
            if (exposure is not null)
                m.Set(GValue.GStrType, "exif-ifd2-ExposureTime", $"{exposure} ({exposure} sec., Rational, 1 components, 8 bytes)");
            if (fNumber is not null)
                m.Set(GValue.GStrType, "exif-ifd2-FNumber", $"{fNumber} (f/{fNumber}, Rational, 1 components, 8 bytes)");
        });
        tagged.Jpegsave(path, q: 90);
        return path;
    }

    /// <summary>A flat-color image of the given sRGB value, saved as a JPEG converted to and tagged as Display P3.</summary>
    public static string P3Jpeg(string path, byte r, byte g, byte b)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var srgb = Image.Black(64, 64).NewFromImage(r, g, b).Copy(interpretation: Enums.Interpretation.Srgb);
        using var p3 = srgb.IccTransform("p3", inputProfile: "srgb", embedded: false);
        p3.Jpegsave(path, q: 95);
        return path;
    }

    /// <summary>A 16-bit RGB TIFF, like a raw converter's hand-off file.</summary>
    public static string Tiff16(string path, int width = 1200, int height = 800)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var x = Image.Xyz(width, height);
        using var r = x[0] * (65535.0 / width);
        using var g = x[1] * (65535.0 / height);
        using var rgb = r.Bandjoin(g, r * 0 + 30000).Cast(Enums.BandFormat.Ushort).Copy(interpretation: Enums.Interpretation.Rgb16);
        rgb.Tiffsave(path, compression: Enums.ForeignTiffCompression.Lzw);
        return path;
    }
}
