using System.Globalization;

namespace Yape.Host.Develop.Looks;

/// <summary>
/// A look from a `.cube` 3D LUT you dropped into the looks folder (a film emulation pack, a camera maker's
/// recipe, your own grade). Taken as sRGB-encoded in and out — what photo LUTs are made for; a LUT made for
/// log video footage will look flat and wrong, as it would anywhere else. Trilinear interpolation.
/// </summary>
public sealed class CubeLook : ILook
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Group => "Imported";
    public string? Description { get; init; }

    int _n;
    float[] _table = [];
    double _min = 0, _max = 1;

    /// <summary>Parses a .cube file (Adobe / Resolve format); throws FormatException if it isn't one.</summary>
    public static CubeLook Load(string path)
    {
        var look = new CubeLook
        {
            Id = "cube:" + Path.GetFileName(path),
            Name = Path.GetFileNameWithoutExtension(path),
            Description = "Imported from " + Path.GetFileName(path),
        };
        var values = new List<float>();
        foreach (var raw in File.ReadLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var parts = line.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            switch (parts[0].ToUpperInvariant())
            {
                case "TITLE":
                    continue;
                case "LUT_1D_SIZE":
                    throw new FormatException("A 1D LUT; only 3D LUTs are supported as looks.");
                case "LUT_3D_SIZE":
                    look._n = int.Parse(parts[1], CultureInfo.InvariantCulture);
                    if (look._n is < 2 or > 129) throw new FormatException($"LUT size {look._n} is out of range.");
                    continue;
                case "DOMAIN_MIN":
                    look._min = double.Parse(parts[1], CultureInfo.InvariantCulture);
                    continue;
                case "DOMAIN_MAX":
                    look._max = double.Parse(parts[1], CultureInfo.InvariantCulture);
                    continue;
            }
            if (parts.Length < 3 || !char.IsAsciiDigit(parts[0][0]) && parts[0][0] is not ('-' or '.')) continue;
            for (var i = 0; i < 3; i++) values.Add(float.Parse(parts[i], CultureInfo.InvariantCulture));
        }
        if (look._n == 0 || values.Count != look._n * look._n * look._n * 3)
            throw new FormatException("Not a 3D .cube LUT (size missing or the wrong number of entries).");
        look._table = values.ToArray();
        return look;
    }

    public void Apply(ref double r, ref double g, ref double b)
    {
        var n = _n;
        var span = _max - _min;
        double F(double v) => Math.Clamp((v - _min) / span, 0, 1) * (n - 1);
        var fr = F(r);
        var fg = F(g);
        var fb = F(b);
        int r0 = Math.Min((int)fr, n - 2), g0 = Math.Min((int)fg, n - 2), b0 = Math.Min((int)fb, n - 2);
        double dr = fr - r0, dg = fg - g0, db = fb - b0;
        // .cube order: red changes fastest.
        int Idx(int ri, int gi, int bi) => ((bi * n + gi) * n + ri) * 3;
        Span<double> o = stackalloc double[3];
        for (var c = 0; c < 3; c++)
        {
            double V(int ri, int gi, int bi) => _table[Idx(ri, gi, bi) + c];
            var c00 = V(r0, g0, b0) * (1 - dr) + V(r0 + 1, g0, b0) * dr;
            var c10 = V(r0, g0 + 1, b0) * (1 - dr) + V(r0 + 1, g0 + 1, b0) * dr;
            var c01 = V(r0, g0, b0 + 1) * (1 - dr) + V(r0 + 1, g0, b0 + 1) * dr;
            var c11 = V(r0, g0 + 1, b0 + 1) * (1 - dr) + V(r0 + 1, g0 + 1, b0 + 1) * dr;
            o[c] = (c00 * (1 - dg) + c10 * dg) * (1 - db) + (c01 * (1 - dg) + c11 * dg) * db;
        }
        r = Math.Clamp(o[0], 0, 1);
        g = Math.Clamp(o[1], 0, 1);
        b = Math.Clamp(o[2], 0, 1);
    }
}
