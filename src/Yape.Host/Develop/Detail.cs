using System.Buffers;

namespace Yape.Host.Develop;

/// <summary>
/// Clarity and sharpening (docs/design.md §6), as one pass over luminance in C#: both are "the difference
/// from a blur, added back" — clarity from a wide blur (local contrast, mostly in the midtones), sharpening
/// from a narrow one (edges, with small differences left alone so noise and flat skies don't sharpen).
/// The same luminance delta goes onto R, G and B, so neither shifts color. Radii are relative to the
/// image's size: a 1600 px preview and a 6000 px export look alike.
/// </summary>
public static class Detail
{
    public static void Apply(ushort[] data, int w, int h, double clarity, double sharpening)
    {
        var n = w * h;
        var scale = Math.Max(w, h) / 2400.0;
        var pool = ArrayPool<float>.Shared;
        var y = pool.Rent(n);
        var delta = pool.Rent(n);
        try
        {
            Parallel.For(0, h, row =>
            {
                for (int x = 0, i = row * w, k = row * w * 3; x < w; x++, i++, k += 3)
                {
                    y[i] = (0.2126f * data[k] + 0.7152f * data[k + 1] + 0.0722f * data[k + 2]) / 65535f;
                    delta[i] = 0;
                }
            });

            if (clarity != 0) Clarity(y, delta, w, h, (float)(clarity * 0.7), Math.Max(2, Math.Max(w, h) * 0.012));
            if (sharpening > 0) Sharpen(y, delta, w, h, (float)(sharpening * 3), Math.Max(0.5, 0.7 * scale));

            Parallel.For(0, h, row =>
            {
                for (int x = 0, i = row * w, k = row * w * 3; x < w; x++, i++, k += 3)
                {
                    var d = (int)(delta[i] * 65535f);
                    if (d == 0) continue;
                    data[k] = (ushort)Math.Clamp(data[k] + d, 0, 65535);
                    data[k + 1] = (ushort)Math.Clamp(data[k + 1] + d, 0, 65535);
                    data[k + 2] = (ushort)Math.Clamp(data[k + 2] + d, 0, 65535);
                }
            });
        }
        finally
        {
            pool.Return(y);
            pool.Return(delta);
        }
    }

    /// <summary>
    /// Local contrast. The wide blur is computed on a copy shrunk by about σ/4 (box-averaged) and read back
    /// bilinearly: a blur that wide has no detail a full-resolution pass would add, at 1/16 of the work.
    /// Weighted toward the midtones, so it doesn't clip highlights or block up shadows.
    /// </summary>
    static void Clarity(float[] y, float[] delta, int w, int h, float amount, double sigma)
    {
        var f = Math.Max(1, (int)(sigma / 4));
        var sw = (w + f - 1) / f;
        var sh = (h + f - 1) / f;
        var pool = ArrayPool<float>.Shared;
        var small = pool.Rent(sw * sh);
        try
        {
            Parallel.For(0, sh, sy =>
            {
                for (var sx = 0; sx < sw; sx++)
                {
                    float sum = 0;
                    var count = 0;
                    for (var yy = sy * f; yy < Math.Min(h, sy * f + f); yy++)
                        for (var xx = sx * f; xx < Math.Min(w, sx * f + f); xx++)
                        {
                            sum += y[yy * w + xx];
                            count++;
                        }
                    small[sy * sw + sx] = sum / count;
                }
            });
            var blurred = Gaussian(small, sw, sh, sigma / f);
            try
            {
                Parallel.For(0, h, row =>
                {
                    var gy = Math.Clamp((row + 0.5f) / f - 0.5f, 0, sh - 1);
                    var y0 = (int)gy;
                    var y1 = Math.Min(sh - 1, y0 + 1);
                    var fy = gy - y0;
                    for (var x = 0; x < w; x++)
                    {
                        var gx = Math.Clamp((x + 0.5f) / f - 0.5f, 0, sw - 1);
                        var x0 = (int)gx;
                        var x1 = Math.Min(sw - 1, x0 + 1);
                        var fx = gx - x0;
                        var big = (blurred[y0 * sw + x0] * (1 - fx) + blurred[y0 * sw + x1] * fx) * (1 - fy)
                            + (blurred[y1 * sw + x0] * (1 - fx) + blurred[y1 * sw + x1] * fx) * fy;
                        var i = row * w + x;
                        var v = y[i];
                        delta[i] += amount * (v - big) * 4 * v * (1 - v);
                    }
                });
            }
            finally
            {
                pool.Return(blurred);
            }
        }
        finally
        {
            pool.Return(small);
        }
    }

    /// <summary>Unsharp mask on luminance, with a soft threshold: differences under ~1 % are left alone.</summary>
    static void Sharpen(float[] y, float[] delta, int w, int h, float amount, double sigma)
    {
        var blurred = Gaussian(y, w, h, sigma);
        try
        {
            const float threshold = 0.01f;
            Parallel.For(0, h, row =>
            {
                for (int x = 0, i = row * w; x < w; x++, i++)
                {
                    var d = y[i] - blurred[i];
                    var a = Math.Abs(d);
                    // Below the threshold fades in instead of switching on, so there's no visible step.
                    var gate = a >= threshold ? 1 : a / threshold;
                    delta[i] += amount * d * gate;
                }
            });
        }
        finally
        {
            ArrayPool<float>.Shared.Return(blurred);
        }
    }

    /// <summary>Separable Gaussian blur, edges clamped; returns a pooled array (the caller returns it).</summary>
    static float[] Gaussian(float[] src, int w, int h, double sigma)
    {
        var r = Math.Max(1, (int)Math.Ceiling(sigma * 3));
        var kernel = new float[2 * r + 1];
        float sum = 0;
        for (var i = -r; i <= r; i++) sum += kernel[i + r] = (float)Math.Exp(-i * i / (2 * sigma * sigma));
        for (var i = 0; i < kernel.Length; i++) kernel[i] /= sum;

        var pool = ArrayPool<float>.Shared;
        var tmp = pool.Rent(w * h);
        var dst = pool.Rent(w * h);
        try
        {
            Parallel.For(0, h, row =>
            {
                var o = row * w;
                for (var x = 0; x < w; x++)
                {
                    float acc = 0;
                    for (var k = -r; k <= r; k++) acc += kernel[k + r] * src[o + Math.Clamp(x + k, 0, w - 1)];
                    tmp[o + x] = acc;
                }
            });
            Parallel.For(0, h, row =>
            {
                for (var x = 0; x < w; x++)
                {
                    float acc = 0;
                    for (var k = -r; k <= r; k++) acc += kernel[k + r] * tmp[Math.Clamp(row + k, 0, h - 1) * w + x];
                    dst[row * w + x] = acc;
                }
            });
            return dst;
        }
        finally
        {
            pool.Return(tmp);
        }
    }
}
