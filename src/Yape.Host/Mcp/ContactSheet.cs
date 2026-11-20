using NetVips;

namespace Yape.Host.Mcp;

/// <summary>
/// Several photos in one image, numbered (docs/design.md §9): Claude compares a whole burst in one look and
/// answers by number — a fraction of the tokens of one image per photo. The numbers are drawn from a tiny
/// built-in bitmap font, so this needs no font library.
/// </summary>
public static class ContactSheet
{
    public const int MaxPhotos = 16;

    /// <summary>Lays the JPEGs out on a grid (up to 4 across), each fitted into a `cell` px square and numbered 1…n.</summary>
    public static byte[] Render(IReadOnlyList<byte[]> jpegs, int cell = 256)
    {
        var n = jpegs.Count;
        var cols = n <= 4 ? n : 4;
        var rows = (n + cols - 1) / cols;
        var canvas = Image.Black(cols * cell, rows * cell, bands: 3).NewFromImage(28, 28, 28).Cast(Enums.BandFormat.Uchar);
        for (var i = 0; i < n; i++)
        {
            var x = i % cols * cell;
            var y = i / cols * cell;
            using var thumb = Image.ThumbnailBuffer(jpegs[i], cell - 8, height: cell - 8);
            using var rgb = thumb.Bands == 3 ? thumb.Copy() : thumb.Colourspace(Enums.Interpretation.Srgb).ExtractBand(0, n: 3);
            var next = canvas.Insert(rgb, x + (cell - rgb.Width) / 2, y + (cell - rgb.Height) / 2);
            canvas.Dispose();
            using var label = Label((i + 1).ToString());
            canvas = next.Insert(label, x + 6, y + 6);
            next.Dispose();
        }
        using (canvas)
            return canvas.JpegsaveBuffer(q: 80, keep: Enums.ForeignKeep.None);
    }

    // 5×7 digits, one string per row.
    static readonly string[][] Digits =
    [
        ["01110", "10001", "10011", "10101", "11001", "10001", "01110"],
        ["00100", "01100", "00100", "00100", "00100", "00100", "01110"],
        ["01110", "10001", "00001", "00010", "00100", "01000", "11111"],
        ["11110", "00001", "00001", "01110", "00001", "00001", "11110"],
        ["00010", "00110", "01010", "10010", "11111", "00010", "00010"],
        ["11111", "10000", "11110", "00001", "00001", "10001", "01110"],
        ["00110", "01000", "10000", "11110", "10001", "10001", "01110"],
        ["11111", "00001", "00010", "00100", "01000", "01000", "01000"],
        ["01110", "10001", "10001", "01110", "10001", "10001", "01110"],
        ["01110", "10001", "10001", "01111", "00001", "00010", "01100"],
    ];

    /// <summary>A number in yellow on a dark box: legible on any photo.</summary>
    static Image Label(string text)
    {
        const int scale = 4;
        const int pad = 5;
        var w = pad * 2 + text.Length * 6 * scale - scale;
        var h = pad * 2 + 7 * scale;
        var px = new byte[w * h * 3];
        for (var i = 0; i < px.Length; i += 3)
        {
            px[i] = 12;
            px[i + 1] = 12;
            px[i + 2] = 12;
        }
        for (var c = 0; c < text.Length; c++)
        {
            var glyph = Digits[text[c] - '0'];
            for (var gy = 0; gy < 7; gy++)
                for (var gx = 0; gx < 5; gx++)
                {
                    if (glyph[gy][gx] != '1') continue;
                    for (var sy = 0; sy < scale; sy++)
                        for (var sx = 0; sx < scale; sx++)
                        {
                            var x = pad + c * 6 * scale + gx * scale + sx;
                            var y = pad + gy * scale + sy;
                            var k = (y * w + x) * 3;
                            px[k] = 255;
                            px[k + 1] = 214;
                            px[k + 2] = 64;
                        }
                }
        }
        return Image.NewFromMemory(px, w, h, 3, Enums.BandFormat.Uchar);
    }
}
