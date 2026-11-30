using NetVips;

namespace Yape.Host.Develop;

/// <summary>A rendered photo in memory: interleaved 16-bit sRGB.</summary>
public sealed record Pixels(ushort[] Data, int Width, int Height)
{
    public int LongEdge => Math.Max(Width, Height);

    public Image ToImage() =>
        Image.NewFromMemory(Data, Width, Height, 3, Enums.BandFormat.Ushort).Copy(interpretation: Enums.Interpretation.Rgb16);

    public static Pixels From(Image img)
    {
        using var rgb = img.Bands == 3 && img.Format == Enums.BandFormat.Ushort ? img.Copy() : img.Colourspace(Enums.Interpretation.Rgb16);
        return new Pixels(rgb.WriteToMemory<ushort>(), rgb.Width, rgb.Height);
    }
}

/// <summary>
/// The one renderer behind previews, edited thumbnails and exports (docs/design.md §6): decode upright to
/// 16-bit sRGB → geometry → healed spots → the recipe's color LUT → spatial effects (clarity, sharpening, vignette, grain) in libvips.
/// Spatial radii are relative to the image's size, so a half-size preview looks like the full-size export.
/// </summary>
public static class Renderer
{
    /// <summary>
    /// The photo upright, in 16-bit sRGB, at most <paramref name="size"/> px on the long edge (0 = full size).
    /// JPEGs go through libvips' thumbnail (shrink-on-load, so a 2560 px preview never decodes 24 MP); TIFFs
    /// keep their 16 bits through the color conversion instead of being squeezed to 8 first.
    /// </summary>
    public static Pixels Load(string path, int size)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".jpg" or ".jpeg" or ".jpe")
        {
            var edge = size > 0 ? size : 1_000_000;
            using var img = Library.Thumbnails.LoadSrgb8(path, edge);
            using var wide = img.Colourspace(Enums.Interpretation.Rgb16);
            return Pixels.From(wide);
        }

        using var src = Image.NewFromFile(path, access: Enums.Access.Random);
        var cur = src.Autorot();
        if (cur.HasAlpha()) cur = cur.Flatten(background: [Math.Pow(2, cur.Format == Enums.BandFormat.Uchar ? 8 : 16) / 6]);
        // An embedded profile (a raw converter's ProPhoto / Adobe RGB) is converted to sRGB at 16 bits;
        // untagged is taken as sRGB already.
        cur = cur.Contains("icc-profile-data")
            ? cur.IccTransform("srgb", depth: 16, embedded: true, intent: Enums.Intent.Perceptual)
            : cur.Colourspace(Enums.Interpretation.Rgb16);
        if (size > 0 && Math.Max(cur.Width, cur.Height) > size)
            cur = cur.Resize((double)size / Math.Max(cur.Width, cur.Height), kernel: Enums.Kernel.Lanczos3);
        using (cur)
            return Pixels.From(cur);
    }

    /// <summary>
    /// Applies a recipe to a decoded photo; the input is left untouched. All in C# over the 16-bit pixels,
    /// row-parallel: the color LUT with the vignette folded in, then clarity and sharpening on luminance
    /// (Detail.cs), then grain — last, so it isn't sharpened. (libvips did the spatial part at first; its
    /// RGB → Lab → RGB round trips made a slider drag stutter.)
    /// </summary>
    public static Pixels Apply(Pixels src, Recipe recipe, long seed, List<(string, double)>? timings = null, bool geometry = true,
        Func<string, Ai.AiMaskMap?>? ai = null)
    {
        if (recipe.IsNeutral) return src;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        void Mark(string step) => timings?.Add((step, sw.Elapsed.TotalMilliseconds));
        if (geometry && recipe.HasGeometry)
        {
            src = Geometry(src, recipe);
            Mark("geometry");
        }
        if (recipe with { Rotate = 0, Angle = 0, Crop = null } is { IsNeutral: true }) return src;

        var (w, h) = (src.Width, src.Height);
        // Spots are healed first, on the photo as it came (a copy: the preview's proxy is shared), so the color and
        // detail work after treats the patch like everything around it.
        if (recipe.Heal is { Length: > 0 })
        {
            src = src with { Data = (ushort[])src.Data.Clone() };
            Heal.Apply(src.Data, w, h, recipe);
            Mark("heal");
            if (recipe with { Rotate = 0, Angle = 0, Crop = null, Heal = null } is { IsNeutral: true }) return src;
        }
        var lut = ColorLut.Build(recipe);
        // An AI mask whose map isn't there (no model yet) has no effect rather than failing the render.
        var masks = recipe.Masks?.Where(m => m.HasEffect)
            .Select(m => m.Ai
                ? ai?.Invoke(m.Kind) is { } map ? new MaskField(m, ColorLut.Build(m.Over(recipe)), w, h, recipe, map) : null
                : new MaskField(m, ColorLut.Build(m.Over(recipe)), w, h, recipe))
            .OfType<MaskField>().ToArray();
        Mark("lut-build");
        var dst = GC.AllocateUninitializedArray<ushort>(src.Data.Length);
        ColorPass(src.Data, dst, w, h, lut, recipe.Vignette / 100 * 0.6, masks);
        Mark("color");
        var px = new Pixels(dst, w, h);
        if (recipe.Hdr > 0)
        {
            ToneMap.Apply(px, recipe.Hdr / 100);
            Mark("hdr");
        }
        if (recipe.Clarity != 0 || recipe.Sharpening > 0)
        {
            Detail.Apply(px.Data, w, h, recipe.Clarity / 100, recipe.Sharpening / 100);
            Mark("detail");
        }
        if (recipe.Blur > 0 && ai?.Invoke(Ai.ModelStore.Depth) is { } depthMap)
        {
            // Depth and the subject are read like AI masks: through the crop, straightening and turns.
            var depth = new MaskField(new Mask { Kind = Mask.Subject }, null!, w, h, recipe, depthMap);
            var subject = recipe.FocusX is null && ai(Mask.Subject) is { } subjectMap
                ? new MaskField(new Mask { Kind = Mask.Subject }, null!, w, h, recipe, subjectMap)
                : null;
            LensBlur.Apply(px, recipe, depth.At, subject is null ? null : subject.At);
            Mark("blur");
        }
        if (recipe.Grain > 0)
        {
            GrainPass(px.Data, w, h, recipe.Grain / 100, seed);
            Mark("grain");
        }
        return px;
    }

    /// <summary>
    /// Quarter turns, straightening and the crop (docs/design.md §6). Straightening keeps the frame's size
    /// and turns the photo inside it (bicubic); the crop is a rectangle of that frame — the UI keeps it inside
    /// the turned photo, and anything outside would come out black.
    /// </summary>
    public static Pixels Geometry(Pixels px, Recipe r)
    {
        if (!r.HasGeometry) return px;
        using var img = px.ToImage();
        var cur = r.Rotate switch
        {
            1 => img.Rot(Enums.Angle.D90),
            2 => img.Rot(Enums.Angle.D180),
            3 => img.Rot(Enums.Angle.D270),
            _ => img.Copy(),
        };
        var (w, h) = (cur.Width, cur.Height);
        double ox = 0, oy = 0;
        if (r.Angle != 0)
        {
            using var bicubic = Interpolate.NewFromName("bicubic");
            var turned = cur.Rotate(r.Angle, interpolate: bicubic, background: [0]);
            // libvips grows the canvas to hold the turned photo; the frame is its middle, original size.
            ox = (turned.Width - w) / 2.0;
            oy = (turned.Height - h) / 2.0;
            cur.Dispose();
            cur = turned;
        }
        var c = r.Crop ?? new CropRect(0, 0, 1, 1);
        var x0 = Math.Clamp((int)Math.Round(ox + c.X * w), 0, cur.Width - 1);
        var y0 = Math.Clamp((int)Math.Round(oy + c.Y * h), 0, cur.Height - 1);
        var cw = Math.Clamp((int)Math.Round(c.W * w), 1, cur.Width - x0);
        var ch = Math.Clamp((int)Math.Round(c.H * h), 1, cur.Height - y0);
        using (cur)
        using (var cropped = cur.ExtractArea(x0, y0, cw, ch))
            return Pixels.From(cropped);
    }

    /// <summary>
    /// A finished render for a thumbnail, a full-size view or an export: decoded big enough that the crop
    /// comes out at `size` px on the long edge (0 = as big as it gets), the recipe applied, scaled down to fit.
    /// </summary>
    public static Pixels Render(string path, Recipe recipe, int size, long seed, Func<string, Ai.AiMaskMap?>? ai = null)
    {
        var decode = size;
        if (size > 0 && recipe.HasGeometry)
        {
            using var header = Image.NewFromFile(path, access: Enums.Access.Sequential);
            var (w, h) = (header.Width, header.Height);
            if (header.Contains("orientation") && header.Get("orientation") is int o && o >= 5) (w, h) = (h, w);
            decode = (int)Math.Ceiling(size * recipe.DecodeFactor(w, h));
        }
        var px = Apply(Load(path, decode), recipe, seed, ai: ai);
        return size > 0 && px.LongEdge > size ? Scale(px, size) : px;
    }

    /// <summary>A photo's size as shown (its orientation applied), from the header only.</summary>
    public static (int W, int H) UprightSize(string path)
    {
        using var header = Image.NewFromFile(path, access: Enums.Access.Sequential);
        var (w, h) = (header.Width, header.Height);
        if (header.Contains("orientation") && header.Get("orientation") is int o && o >= 5) (w, h) = (h, w);
        return (w, h);
    }

    public static Pixels Scale(Pixels px, int size)
    {
        using var img = px.ToImage();
        using var small = img.Resize((double)size / px.LongEdge, kernel: Enums.Kernel.Lanczos3);
        return Pixels.From(small);
    }

    /// <summary>
    /// A mask laid over a render of w×h px (docs/design.md §6, *Local adjustments*): its strength at each pixel,
    /// and the LUT of the recipe with its sliders added. Mask coordinates are fractions of the frame before the
    /// crop, so pixels are mapped back through the crop rectangle first; distances are in frame pixels, so a
    /// circle stays round in a wide photo.
    /// </summary>
    public sealed class MaskField
    {
        public readonly ColorLut Lut;
        readonly bool _linear, _invert;
        // Linear: t = t0 + tx·x + ty·y, 0 at the start line, 1 at the end line.
        readonly double _t0, _tx, _ty;
        // Radial: frame-px center, axes (unit vectors over the radii), the solid core's radius (1 = hard edge).
        readonly double _cx, _cy, _ux, _uy, _vx, _vy, _inner;
        readonly double _ox, _oy;
        // AI: the map over the upright original, and the way back to it: frame size, straightening, quarter turns.
        readonly Ai.AiMaskMap? _map;
        readonly double _fw, _fh, _cos, _sin;
        readonly int _rotate;

        public MaskField(Mask m, ColorLut lut, int w, int h, Recipe recipe, Ai.AiMaskMap? map = null)
        {
            Lut = lut;
            var c = recipe.Crop ?? new CropRect(0, 0, 1, 1);
            var fw = w / c.W;
            var fh = h / c.H;
            // Pixel (x, y) of the render, at its center, in frame px.
            _ox = c.X * fw + 0.5;
            _oy = c.Y * fh + 0.5;
            _linear = m.Kind == Mask.Linear;
            _invert = m.Invert;
            if (map is not null)
            {
                _map = map;
                (_fw, _fh) = (fw, fh);
                var a = recipe.Angle * Math.PI / 180;
                (_cos, _sin) = (Math.Cos(a), Math.Sin(a));
                _rotate = recipe.Rotate;
            }
            else if (_linear)
            {
                double x1 = m.X1 * fw, y1 = m.Y1 * fh, dx = m.X2 * fw - x1, dy = m.Y2 * fh - y1;
                var len2 = Math.Max(dx * dx + dy * dy, 1e-9);
                _tx = dx / len2;
                _ty = dy / len2;
                _t0 = -(x1 * dx + y1 * dy) / len2;
            }
            else
            {
                _cx = m.Cx * fw;
                _cy = m.Cy * fh;
                var a = m.Rotation * Math.PI / 180;
                double rx = Math.Max(m.Rx * fw, 0.5), ry = Math.Max(m.Ry * fh, 0.5);
                _ux = Math.Cos(a) / rx;
                _uy = Math.Sin(a) / rx;
                _vx = -Math.Sin(a) / ry;
                _vy = Math.Cos(a) / ry;
                // A little softness even at 0 %, so the edge doesn't alias.
                _inner = 1 - Math.Clamp((m.Feather ?? 50) / 100, 0.02, 1);
            }
        }

        /// <summary>0…1 at pixel (x, y) of the render.</summary>
        public float At(int x, int y)
        {
            double fx = _ox + x, fy = _oy + y, a;
            if (_map is not null)
                a = _map.Sample(ToOriginal(fx, fy, out var v), v);
            else if (_linear)
                a = 1 - Smooth(_t0 + _tx * fx + _ty * fy);
            else
            {
                double dx = fx - _cx, dy = fy - _cy;
                double u = dx * _ux + dy * _uy, v = dx * _vx + dy * _vy;
                var r = Math.Sqrt(u * u + v * v);
                a = r <= _inner ? 1 : 1 - Smooth((r - _inner) / (1 - _inner));
            }
            return (float)(_invert ? 1 - a : a);
        }

        /// <summary>
        /// Frame px → fractions of the upright original: undo the straightening (the photo was turned clockwise
        /// about the frame's center), then the quarter turns (Renderer.Geometry, backwards).
        /// </summary>
        double ToOriginal(double fx, double fy, out double v0)
        {
            double dx = fx - _fw / 2, dy = fy - _fh / 2;
            var u = (_fw / 2 + dx * _cos + dy * _sin) / _fw;
            var v = (_fh / 2 - dx * _sin + dy * _cos) / _fh;
            switch (_rotate)
            {
                case 1: v0 = 1 - u; return v;
                case 2: v0 = 1 - v; return 1 - u;
                case 3: v0 = u; return 1 - v;
                default: v0 = v; return u;
            }
        }

        static double Smooth(double t)
        {
            t = Math.Clamp(t, 0, 1);
            return t * t * (3 - 2 * t);
        }
    }

    /// <summary>
    /// The LUT, the masks (each adds α·(its LUT − the global LUT), so overlapping masks add up), and the
    /// vignette as a multiply by 1 + k·r² (r² from the center, 1 at the corners): negative k darkens the edges,
    /// ±60 % at the corners at the slider's ends. Row-parallel.
    /// </summary>
    static void ColorPass(ushort[] src, ushort[] dst, int w, int h, ColorLut lut, double vignette, MaskField[]? masks = null)
    {
        var dx2 = new float[w];
        for (var x = 0; x < w; x++)
        {
            var d = (x + 0.5f - w / 2f) / (w / 2f);
            dx2[x] = d * d;
        }
        var k = (float)vignette;
        Parallel.For(0, h, y =>
        {
            var dy = (y + 0.5f - h / 2f) / (h / 2f);
            var dy2 = dy * dy;
            var row = y * w * 3;
            for (var x = 0; x < w; x++)
            {
                var i = row + x * 3;
                lut.Lookup(src[i], src[i + 1], src[i + 2], out var r, out var g, out var b);
                if (masks is { Length: > 0 })
                {
                    float sr = r, sg = g, sb = b;
                    foreach (var mask in masks)
                    {
                        var a = mask.At(x, y);
                        if (a < 1f / 512) continue;
                        mask.Lut.Lookup(src[i], src[i + 1], src[i + 2], out var mr, out var mg, out var mb);
                        sr += a * (mr - r);
                        sg += a * (mg - g);
                        sb += a * (mb - b);
                    }
                    r = (ushort)Math.Clamp((int)(sr + 0.5f), 0, 65535);
                    g = (ushort)Math.Clamp((int)(sg + 0.5f), 0, 65535);
                    b = (ushort)Math.Clamp((int)(sb + 0.5f), 0, 65535);
                }
                if (k != 0)
                {
                    var m = 1 + k * (dx2[x] + dy2) / 2;
                    r = (ushort)Math.Clamp((int)(r * m), 0, 65535);
                    g = (ushort)Math.Clamp((int)(g * m), 0, 65535);
                    b = (ushort)Math.Clamp((int)(b * m), 0, 65535);
                }
                dst[i] = r;
                dst[i + 1] = g;
                dst[i + 2] = b;
            }
        });
    }

    /// <summary>
    /// Film-like luminance grain: smooth value noise on a grid of cells about 1 px at a 2400 px long edge,
    /// so it's the same grain, relative to the picture, in a preview and in a 6000 px export. Seeded per
    /// photo, so it doesn't crawl from one render to the next. A render smaller than 2400 px can't show
    /// cells under a pixel: those average out, so the amplitude drops the way it would on screen.
    /// </summary>
    static void GrainPass(ushort[] data, int w, int h, double amount, long seed)
    {
        var ideal = Math.Max(w, h) / 2400.0;
        var cell = (float)Math.Max(1, ideal);
        var amp = (float)(amount * 0.06 * 65535 * Math.Min(1, ideal));
        var s = (uint)(seed * 2654435761L);
        Parallel.For(0, h, y =>
        {
            var gy = y / cell;
            var iy = (int)gy;
            var fy = gy - iy;
            var row = y * w * 3;
            for (var x = 0; x < w; x++)
            {
                var gx = x / cell;
                var ix = (int)gx;
                var fx = gx - ix;
                var top = Noise(ix, iy, s) * (1 - fx) + Noise(ix + 1, iy, s) * fx;
                var bottom = Noise(ix, iy + 1, s) * (1 - fx) + Noise(ix + 1, iy + 1, s) * fx;
                var n = (int)((top * (1 - fy) + bottom * fy) * amp);
                var i = row + x * 3;
                data[i] = (ushort)Math.Clamp(data[i] + n, 0, 65535);
                data[i + 1] = (ushort)Math.Clamp(data[i + 1] + n, 0, 65535);
                data[i + 2] = (ushort)Math.Clamp(data[i + 2] + n, 0, 65535);
            }
        });
    }

    /// <summary>A hashed, roughly Gaussian value (mean 0, sigma about 1) per grain cell.</summary>
    static float Noise(int x, int y, uint seed)
    {
        var h = (uint)x * 0x8da6b343u ^ (uint)y * 0xd8163841u ^ seed;
        h ^= h >> 15;
        h *= 0x2c1b3c6du;
        h ^= h >> 12;
        h *= 0x297a2d39u;
        h ^= h >> 15;
        // Two uniforms from one hash, summed: a triangular distribution, scaled to sigma 1.
        var a = (h & 0xffff) / 65536f;
        var b = (h >> 16) / 65536f;
        return (a + b - 1) * 2.449f;
    }

    /// <summary>8-bit sRGB JPEG. Previews skip Huffman optimization (a second pass, ~30 % of the encode).</summary>
    public static byte[] Jpeg(Pixels px, int quality, bool optimize = true)
    {
        // 16 → 8 bit here (rounded) rather than through a libvips colourspace pass.
        var bytes = GC.AllocateUninitializedArray<byte>(px.Data.Length);
        var d = px.Data;
        Parallel.For(0, px.Height, row =>
        {
            var end = (row + 1) * px.Width * 3;
            for (var i = row * px.Width * 3; i < end; i++) bytes[i] = (byte)((d[i] * 255 + 32767) / 65535);
        });
        using var img = Image.NewFromMemory(bytes, px.Width, px.Height, 3, Enums.BandFormat.Uchar);
        using var srgb8 = img.Copy(interpretation: Enums.Interpretation.Srgb);
        return srgb8.JpegsaveBuffer(q: quality, optimizeCoding: optimize, keep: Enums.ForeignKeep.None);
    }

    /// <summary>
    /// Luminance and per-channel histograms of an 8-bit view of the render, 64 bins each, sampled on a
    /// grid (an exact count of 4 MP would cost more than the render's color pass).
    /// </summary>
    public static Histogram Histogram(Pixels px)
    {
        const int bins = 64;
        var r = new int[bins];
        var g = new int[bins];
        var b = new int[bins];
        var l = new int[bins];
        var step = Math.Max(1, (int)Math.Sqrt(px.Width * (double)px.Height / 250_000));
        var d = px.Data;
        for (var y = 0; y < px.Height; y += step)
            for (var x = 0; x < px.Width; x += step)
            {
                var k = (y * px.Width + x) * 3;
                int rr = d[k] >> 10, gg = d[k + 1] >> 10, bb = d[k + 2] >> 10;
                r[rr]++;
                g[gg]++;
                b[bb]++;
                l[(int)(0.2126 * d[k] + 0.7152 * d[k + 1] + 0.0722 * d[k + 2]) >> 10]++;
            }
        return new Histogram(r, g, b, l);
    }
}

public sealed record Histogram(int[] R, int[] G, int[] B, int[] L);
