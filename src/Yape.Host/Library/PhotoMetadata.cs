using System.Globalization;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;
using MetadataExtractor.Formats.Jpeg;
using MetadataExtractor.Formats.Xmp;
using Directory = MetadataExtractor.Directory;

namespace Yape.Host.Library;

/// <summary>What the scan reads from a file's headers — never the pixels.</summary>
public sealed record PhotoMetadata(
    int? Width,
    int? Height,
    int? Orientation,
    string? TakenAt,
    string? Camera,
    string? Lens,
    int? Iso,
    string? Exposure,
    double? Aperture,
    double? FocalLength,
    int? XmpRating = null,
    string? XmpLabel = null)
{
    public static readonly PhotoMetadata Empty = new(null, null, null, null, null, null, null, null, null, null);

    /// <summary>
    /// EXIF via MetadataExtractor (headers only, so a 140 MB TIFF costs the same as a JPEG). A file it
    /// can't parse still gets into the library; it just has no metadata.
    /// </summary>
    public static PhotoMetadata Read(string path)
    {
        IReadOnlyList<Directory> dirs;
        try
        {
            dirs = ImageMetadataReader.ReadMetadata(path);
        }
        catch (Exception e) when (e is ImageProcessingException or IOException)
        {
            return Empty;
        }

        var ifd0 = dirs.OfType<ExifIfd0Directory>().FirstOrDefault();
        var sub = dirs.OfType<ExifSubIfdDirectory>().FirstOrDefault();
        var jpeg = dirs.OfType<JpegDirectory>().FirstOrDefault();

        int? Int(Directory? d, int tag) => d is not null && d.TryGetInt32(tag, out var v) ? v : null;
        double? Ratio(Directory? d, int tag) =>
            d is not null && d.TryGetRational(tag, out var r) && r.Denominator != 0 ? Math.Round(r.ToDouble(), 2) : null;
        string? Text(Directory? d, int tag) => d?.GetString(tag)?.Trim().TrimEnd('\0') is { Length: > 0 } s ? s : null;

        // Pixel size: the JPEG frame header, or the TIFF's own first IFD.
        var width = jpeg is not null ? Int(jpeg, JpegDirectory.TagImageWidth) : Int(ifd0, ExifDirectoryBase.TagImageWidth);
        var height = jpeg is not null ? Int(jpeg, JpegDirectory.TagImageHeight) : Int(ifd0, ExifDirectoryBase.TagImageHeight);
        var orientation = Int(ifd0, ExifDirectoryBase.TagOrientation);
        // 5–8 are rotated by 90°: the photo is displayed with width and height swapped.
        if (orientation is >= 5 and <= 8) (width, height) = (height, width);

        string? takenAt = null;
        if (sub is not null && sub.TryGetDateTime(ExifDirectoryBase.TagDateTimeOriginal, out var t))
            takenAt = t.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);

        string? exposure = null;
        if (sub is not null && sub.TryGetRational(ExifDirectoryBase.TagExposureTime, out var et) && et.Numerator != 0 && et.Denominator != 0)
        {
            var seconds = et.ToDouble();
            exposure = seconds >= 1
                ? seconds.ToString("0.#", CultureInfo.InvariantCulture)
                : $"1/{Math.Round(1 / seconds):0}";
        }

        // Marks another tool wrote into the file itself (Lightroom does for JPEGs): seed ours from them.
        int? xmpRating = null;
        string? xmpLabel = null;
        if (dirs.OfType<XmpDirectory>().FirstOrDefault()?.XmpMeta is { } xmp)
        {
            try
            {
                if (int.TryParse(xmp.GetPropertyString("http://ns.adobe.com/xap/1.0/", "Rating"), out var rating)) xmpRating = rating;
                xmpLabel = xmp.GetPropertyString("http://ns.adobe.com/xap/1.0/", "Label");
            }
            catch (XmpCore.XmpException)
            {
            }
        }

        return new PhotoMetadata(
            width,
            height,
            orientation,
            takenAt,
            CameraName(Text(ifd0, ExifDirectoryBase.TagMake), Text(ifd0, ExifDirectoryBase.TagModel)),
            Text(sub, ExifDirectoryBase.TagLensModel),
            Int(sub, ExifDirectoryBase.TagIsoEquivalent),
            exposure,
            Ratio(sub, ExifDirectoryBase.TagFNumber),
            Ratio(sub, ExifDirectoryBase.TagFocalLength),
            xmpRating,
            xmpLabel);
    }

    /// <summary>"Canon" + "Canon EOS R6" → "Canon EOS R6"; "NIKON CORPORATION" + "NIKON Z 6" → "NIKON Z 6".</summary>
    public static string? CameraName(string? make, string? model)
    {
        if (model is null) return make;
        if (make is null) return model;
        var brand = make.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? make;
        return model.StartsWith(brand, StringComparison.OrdinalIgnoreCase) ? model : $"{make} {model}";
    }
}
