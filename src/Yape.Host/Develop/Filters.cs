namespace Yape.Host.Develop;

/// <summary>Box filtering and block downsampling on float planes, shared by mask refinement and tone mapping.</summary>
public static class Filters
{
    /// <summary>Averages sub×sub blocks (the last ones may be partial).</summary>
    public static float[] Down(float[] src, int w, int h, int sub)
    {
        if (sub == 1) return (float[])src.Clone();
        var (lw, lh) = ((w + sub - 1) / sub, (h + sub - 1) / sub);
        var dst = new float[lw * lh];
        Parallel.For(0, lh, ly =>
        {
            for (var lx = 0; lx < lw; lx++)
            {
                float sum = 0;
                var count = 0;
                for (var y = ly * sub; y < Math.Min(h, ly * sub + sub); y++)
                    for (var x = lx * sub; x < Math.Min(w, lx * sub + sub); x++)
                    {
                        sum += src[y * w + x];
                        count++;
                    }
                dst[ly * lw + lx] = sum / count;
            }
        });
        return dst;
    }

    public static double Smooth(double t)
    {
        t = Math.Clamp(t, 0, 1);
        return t * t * (3 - 2 * t);
    }

    /// <summary>Mean over a (2r+1)² window, clipped at the borders: running sums along rows, then columns.</summary>
    public static float[] Box(float[] src, int w, int h, int r)
    {
        var tmp = new float[src.Length];
        var dst = new float[src.Length];
        Parallel.For(0, h, y =>
        {
            var row = y * w;
            double sum = 0;
            for (var x = 0; x <= Math.Min(r, w - 1); x++) sum += src[row + x];
            for (var x = 0; x < w; x++)
            {
                var lo = x - r;
                var hi = x + r;
                tmp[row + x] = (float)(sum / (Math.Min(hi, w - 1) - Math.Max(lo, 0) + 1));
                if (hi + 1 < w) sum += src[row + hi + 1];
                if (lo >= 0) sum -= src[row + lo];
            }
        });
        // Columns: running sums per column, swept down the image a row at a time (cache-friendly), the columns
        // split into strips across threads.
        const int strip = 256;
        Parallel.For(0, (w + strip - 1) / strip, block =>
        {
            var x0 = block * strip;
            var x1 = Math.Min(w, x0 + strip);
            var sums = new double[x1 - x0];
            for (var y = 0; y <= Math.Min(r, h - 1); y++)
                for (var x = x0; x < x1; x++) sums[x - x0] += tmp[y * w + x];
            for (var y = 0; y < h; y++)
            {
                var lo = y - r;
                var hi = y + r;
                var count = (float)(Math.Min(hi, h - 1) - Math.Max(lo, 0) + 1);
                var row = y * w;
                for (var x = x0; x < x1; x++) dst[row + x] = (float)(sums[x - x0] / count);
                if (hi + 1 < h)
                    for (var x = x0; x < x1; x++) sums[x - x0] += tmp[(hi + 1) * w + x];
                if (lo >= 0)
                    for (var x = x0; x < x1; x++) sums[x - x0] -= tmp[lo * w + x];
            }
        });
        return dst;
    }

    /// <summary>Bilinear sample of a lw×lh plane that covers a w×h one block by block (sub px a cell).</summary>
    public static float Up(float[] low, int lw, int lh, int sub, int x, int y)
    {
        var fx = Math.Clamp((x + 0.5f) / sub - 0.5f, 0, lw - 1);
        var fy = Math.Clamp((y + 0.5f) / sub - 0.5f, 0, lh - 1);
        int x0 = (int)fx, y0 = (int)fy;
        int x1 = Math.Min(x0 + 1, lw - 1), y1 = Math.Min(y0 + 1, lh - 1);
        float tx = fx - x0, ty = fy - y0;
        var top = low[y0 * lw + x0] * (1 - tx) + low[y0 * lw + x1] * tx;
        var bottom = low[y1 * lw + x0] * (1 - tx) + low[y1 * lw + x1] * tx;
        return top + (bottom - top) * ty;
    }
}
