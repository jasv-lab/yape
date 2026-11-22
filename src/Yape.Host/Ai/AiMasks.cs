using System.Collections.Concurrent;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using NetVips;
using Yape.Host.Develop;
using Yape.Host.Hosting;

namespace Yape.Host.Ai;

/// <summary>
/// An AI mask of one photo: 0–255 strengths on a grid laid over the upright original (as the camera's
/// orientation shows it, before any turn, straightening or crop). The grid can be squeezed (the models take a
/// square); it's sampled by fractions, so that doesn't matter.
/// </summary>
public sealed class AiMaskMap(byte[] data, int width, int height)
{
    public byte[] Data { get; } = data;
    public int Width { get; } = width;
    public int Height { get; } = height;

    /// <summary>Bilinear strength (0…1) at (u, v), fractions of the upright original; 0 outside it.</summary>
    public float Sample(double u, double v)
    {
        if (u < 0 || v < 0 || u > 1 || v > 1) return 0;
        var x = u * Width - 0.5;
        var y = v * Height - 0.5;
        var x0 = (int)Math.Floor(x);
        var y0 = (int)Math.Floor(y);
        var fx = (float)(x - x0);
        var fy = (float)(y - y0);
        float P(int xx, int yy) => Data[Math.Clamp(yy, 0, Height - 1) * Width + Math.Clamp(xx, 0, Width - 1)];
        var top = P(x0, y0) + (P(x0 + 1, y0) - P(x0, y0)) * fx;
        var bottom = P(x0, y0 + 1) + (P(x0 + 1, y0 + 1) - P(x0, y0 + 1)) * fx;
        return (top + (bottom - top) * fy) / 255f;
    }
}

/// <summary>
/// AI masks (subject, sky): computed once per photo and model, kept as a PNG in the cache
/// (`masks/{fingerprint}-{model}.png`) and a few in memory. Computing needs the model downloaded (ModelStore);
/// without it a mask is simply missing and has no effect.
/// </summary>
public sealed class AiMasks(ILogger<AiMasks> log, string? cacheDir = null)
{
    readonly string _dir = Directory.CreateDirectory(Path.Combine(cacheDir ?? AppPaths.CacheDir, "masks")).FullName;
    readonly ConcurrentDictionary<string, AiMaskMap> _memory = new();
    readonly ConcurrentQueue<string> _order = new();
    readonly ConcurrentDictionary<string, object> _computing = new();
    readonly ConcurrentDictionary<string, Lazy<(InferenceSession Session, string Provider)>> _sessions = new();

    /// <summary>The input as the model takes it: float, or half floats for an fp16 export.</summary>
    static NamedOnnxValue Input(InferenceSession session, string name, DenseTensor<float> input)
    {
        if (session.InputMetadata[name].ElementType != typeof(Float16)) return NamedOnnxValue.CreateFromTensor(name, input);
        var half = new DenseTensor<Float16>(input.Dimensions);
        var src = input.Buffer.Span;
        var dst = half.Buffer.Span;
        for (var i = 0; i < src.Length; i++) dst[i] = (Float16)src[i];
        return NamedOnnxValue.CreateFromTensor(name, half);
    }

    static (float[] Values, int[] Dims) Output(DisposableNamedOnnxValue value)
    {
        if (value.Value is Tensor<Float16> half)
            return (half.ToArray().Select(h => (float)h).ToArray(), half.Dimensions.ToArray());
        var t = value.AsTensor<float>();
        return (t.ToArray(), t.Dimensions.ToArray());
    }

    /// <summary>
    /// The Windows builds of ONNX Runtime send trace events to Microsoft by default (its Privacy.md); yape promises
    /// no telemetry, so they're switched off before the first session.
    /// </summary>
    static readonly Lazy<bool> TelemetryOff = new(() =>
    {
        OrtEnv.Instance().DisableTelemetryEvents();
        return true;
    });

    static string CpuOnlyMarker(ModelInfo m) => ModelStore.PathOf(m) + ".cpu-only";

    /// <summary>
    /// The model's session, made once: on the GPU through DirectML where yape ships with it (Windows: any DirectX 12
    /// GPU) and the model is known to work there, else — or if that can't start — on the CPU. A model that failed
    /// on this GPU once is marked (`{model}.cpu-only` next to it) and never tried there again: a hung GPU resets
    /// the display driver, which nobody should see twice. YAPE_AI_CPU=1 forces the CPU, YAPE_AI_GPU=1 tries every
    /// model on the GPU (for testing other hardware).
    /// </summary>
    (InferenceSession Session, string Provider) Session(ModelInfo model) =>
        _sessions.GetOrAdd(model.Id, id => new Lazy<(InferenceSession, string)>(() =>
        {
            _ = TelemetryOff.Value;
            var path = ModelStore.PathOf(model);
            var tryGpu = (model.Gpu || Environment.GetEnvironmentVariable("YAPE_AI_GPU") == "1")
                         && Environment.GetEnvironmentVariable("YAPE_AI_CPU") != "1"
                         && !File.Exists(CpuOnlyMarker(model));
            if (tryGpu)
            {
                var gpu = new Microsoft.ML.OnnxRuntime.SessionOptions
                {
                    GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                    // What the DirectML provider requires.
                    EnableMemoryPattern = false,
                    ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                };
                try
                {
                    gpu.AppendExecutionProvider_DML(0);
                    return (new InferenceSession(path, gpu), "DirectML");
                }
                catch (Exception e) when (e is OnnxRuntimeException or EntryPointNotFoundException or DllNotFoundException)
                {
                    // The CPU-only build (Linux), or no usable GPU.
                    log.LogInformation("DirectML isn't available ({Reason}); {Model} runs on the CPU", e.Message, model.Id);
                }
                finally
                {
                    gpu.Dispose();
                }
            }
            using var cpu = new Microsoft.ML.OnnxRuntime.SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
            // ONNX Runtime's default (a thread per core) measured best on a hybrid 16-core laptop; this is for trying.
            if (int.TryParse(Environment.GetEnvironmentVariable("YAPE_AI_THREADS"), out var threads) && threads > 0)
                cpu.IntraOpNumThreads = threads;
            return (new InferenceSession(path, cpu), "CPU");
        })).Value;
    readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new();
    const int KeepInMemory = 12;

    // "-r3": refined against the photo in color (Refine); masks made before that are made again.
    string FileOf(string fingerprint, ModelInfo m) => Path.Combine(_dir, $"{fingerprint}-{m.Id}-r3.png");

    /// <summary>Whether the mask exists already (no model needed then).</summary>
    public bool Has(string fingerprint, string kind) =>
        _memory.ContainsKey(Key(fingerprint, kind)) || File.Exists(FileOf(fingerprint, ModelStore.ForKind(kind)));

    static string Key(string fingerprint, string kind) => $"{fingerprint}-{kind}";

    /// <summary>The photo's mask of this kind: from memory, the cache, or computed now (seconds) if the model is there.</summary>
    public AiMaskMap? Get(string path, string fingerprint, string kind)
    {
        var key = Key(fingerprint, kind);
        if (_memory.TryGetValue(key, out var hit)) return hit;
        var model = ModelStore.ForKind(kind);
        // One computation per photo and kind at a time; the others wait for it and read its result.
        lock (_computing.GetOrAdd(key, _ => new object()))
        {
            if (_memory.TryGetValue(key, out hit)) return hit;
            var file = FileOf(fingerprint, model);
            AiMaskMap? map = null;
            if (File.Exists(file))
            {
                try
                {
                    using var img = Image.NewFromFile(file, access: Enums.Access.Sequential);
                    map = new AiMaskMap(img.ExtractBand(0).WriteToMemory<byte>(), img.Width, img.Height);
                }
                catch (VipsException e)
                {
                    log.LogWarning(e, "Unreadable mask {File}; computing it again", file);
                }
            }
            if (map is null)
            {
                if (!ModelStore.IsReady(model)) return null;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var coarse = Compute(path, model);
                var refine = System.Diagnostics.Stopwatch.StartNew();
                var guide = Renderer.Load(path, RefinedSize);
                var tLoad = refine.ElapsedMilliseconds;
                map = Refine(coarse, guide, model.Input, feather: model.Output != "depth");
                log.LogInformation("Refined {Kind} mask to {W}x{H}: decode {Load} ms, filter {Ms} ms", kind, map.Width, map.Height,
                    tLoad, refine.ElapsedMilliseconds - tLoad);
                log.LogInformation("{Kind} mask of {Path} in {Ms} ms", kind, Path.GetFileName(path), sw.ElapsedMilliseconds);
                using var png = Image.NewFromMemory(map.Data, map.Width, map.Height, 1, Enums.BandFormat.Uchar);
                png.Pngsave(file + ".tmp.png", compression: 6);
                File.Move(file + ".tmp.png", file, overwrite: true);
            }
            Remember(key, map);
            return map;
        }
    }

    void Remember(string key, AiMaskMap map)
    {
        if (_memory.TryAdd(key, map)) _order.Enqueue(key);
        while (_memory.Count > KeepInMemory && _order.TryDequeue(out var old)) _memory.TryRemove(old, out _);
    }

    /// <summary>
    /// Runs the model on the upright photo squeezed to its square input, ImageNet-normalized (both models'
    /// upstream preprocessing), and turns the output into 0–255.
    /// </summary>
    /// <summary>Long edge the masks are kept at: refined against the photo there, sampled up for bigger renders.</summary>
    public const int RefinedSize = 2048;
    const int Passes = 3;

    /// <summary>
    /// Snaps a model's coarse mask to the photo's own edges (docs/design.md §6): the mask is scaled up to the guide
    /// (the upright photo, at most 2048 px — aspect-correct, unlike the model's squeezed square) and run through the
    /// color guided filter (He, Sun, Tang 2010): in each window the mask becomes a linear function of the photo's
    /// R, G and B, so a soft 320 px sky edge follows the actual horizon — also where trees and sky are equally
    /// bright but differently colored. The radius covers the blur of the upscaling; eps keeps flat areas (no edge
    /// to follow) as they were. A few passes, each on the last one's result: one pass pulls each side of an edge
    /// toward the mask's mean on that side, which the soft upscaled edge still drags.
    ///
    /// "Fast" variant (He, Sun 2015): the linear coefficients are found at a quarter of the resolution — they
    /// vary slowly — then scaled up and applied to the full-size photo, which is where the edges come from.
    /// 16× fewer pixels for the ~30 box filters.
    /// </summary>
    public static AiMaskMap Refine(AiMaskMap coarse, Pixels guide, int modelInput, float eps = 1e-3f, bool feather = true)
    {
        var (w, h) = (guide.Width, guide.Height);
        var n = w * h;
        var scale = Math.Max(w, h) / (double)modelInput;
        var r = Math.Clamp((int)Math.Ceiling(scale * 2), 2, 24);
        // Scaled up a lot (the 320 px sky model), the mask's soft edge also spills into flat areas next to it, and
        // a guided filter keeps what's in a flat area. So it's made nearly binary first — the edge where the model
        // put it, at 0.5 — and the filter gives softness back only where the photo has it ("guided feathering",
        // He et al.). Not for a fine model (subject, 2×): that would cut its real soft edges, like hair.
        var harden = feather && scale > 3; // never for depth: it's continuous
        // The guide in encoded (perceptual) 0…1, one plane per channel; the mask scaled up to it.
        var I = new float[3][];
        for (var c = 0; c < 3; c++) I[c] = new float[n];
        var p = new float[n];
        Parallel.For(0, h, y =>
        {
            for (var x = 0; x < w; x++)
            {
                var i = y * w + x;
                for (var c = 0; c < 3; c++) I[c][i] = guide.Data[i * 3 + c] / 65535f;
                var v = coarse.Sample((x + 0.5) / w, (y + 0.5) / h);
                p[i] = harden ? (float)Smooth((v - 0.35) / 0.3) : v;
            }
        });

        // The coefficients' resolution: a quarter, unless that would leave the window under ~2 px.
        var sub = Math.Max(1, Math.Min(4, r / 2));
        var (lw, lh) = ((w + sub - 1) / sub, (h + sub - 1) / sub);
        var ln = lw * lh;
        var lr = Math.Max(1, r / sub);
        var Il = new float[3][];
        for (var c = 0; c < 3; c++) Il[c] = Down(I[c], w, h, sub);

        // What doesn't depend on the mask: the guide's window means and its 3×3 covariance (inverted, with eps).
        var mean = new float[3][];
        for (var c = 0; c < 3; c++) mean[c] = Box(Il[c], lw, lh, lr);
        float[] Product(int c1, int c2)
        {
            var prod = new float[ln];
            for (var i = 0; i < ln; i++) prod[i] = Il[c1][i] * Il[c2][i];
            return Box(prod, lw, lh, lr);
        }
        var rr = Product(0, 0); var rg = Product(0, 1); var rb = Product(0, 2);
        var gg = Product(1, 1); var gb = Product(1, 2); var bb = Product(2, 2);
        var inv = new float[6][];
        for (var k = 0; k < 6; k++) inv[k] = new float[ln];
        for (var i = 0; i < ln; i++)
        {
            double mr = mean[0][i], mg = mean[1][i], mb = mean[2][i];
            double a11 = rr[i] - mr * mr + eps, a12 = rg[i] - mr * mg, a13 = rb[i] - mr * mb;
            double a22 = gg[i] - mg * mg + eps, a23 = gb[i] - mg * mb, a33 = bb[i] - mb * mb + eps;
            double c11 = a22 * a33 - a23 * a23, c12 = a13 * a23 - a12 * a33, c13 = a12 * a23 - a13 * a22;
            double c22 = a11 * a33 - a13 * a13, c23 = a12 * a13 - a11 * a23, c33 = a11 * a22 - a12 * a12;
            var det = a11 * c11 + a12 * c12 + a13 * c13;
            if (Math.Abs(det) < 1e-12) det = 1e-12;
            inv[0][i] = (float)(c11 / det); inv[1][i] = (float)(c12 / det); inv[2][i] = (float)(c13 / det);
            inv[3][i] = (float)(c22 / det); inv[4][i] = (float)(c23 / det); inv[5][i] = (float)(c33 / det);
        }

        var Ip = new float[ln];
        var a = new float[3][];
        for (var c = 0; c < 3; c++) a[c] = new float[ln];
        var b = new float[ln];
        for (var pass = 0; pass < Passes; pass++)
        {
            var pl = Down(p, w, h, sub);
            var meanP = Box(pl, lw, lh, lr);
            var cov = new float[3][];
            for (var c = 0; c < 3; c++)
            {
                for (var i = 0; i < ln; i++) Ip[i] = Il[c][i] * pl[i];
                cov[c] = Box(Ip, lw, lh, lr);
            }
            for (var i = 0; i < ln; i++)
            {
                var cr = cov[0][i] - mean[0][i] * meanP[i];
                var cg = cov[1][i] - mean[1][i] * meanP[i];
                var cb = cov[2][i] - mean[2][i] * meanP[i];
                var ar = inv[0][i] * cr + inv[1][i] * cg + inv[2][i] * cb;
                var ag = inv[1][i] * cr + inv[3][i] * cg + inv[4][i] * cb;
                var ab = inv[2][i] * cr + inv[4][i] * cg + inv[5][i] * cb;
                a[0][i] = ar; a[1][i] = ag; a[2][i] = ab;
                b[i] = meanP[i] - ar * mean[0][i] - ag * mean[1][i] - ab * mean[2][i];
            }
            var ma0 = Box(a[0], lw, lh, lr);
            var ma1 = Box(a[1], lw, lh, lr);
            var ma2 = Box(a[2], lw, lh, lr);
            var mb = Box(b, lw, lh, lr);
            // Coefficients scaled up (bilinear), applied to the full-size guide.
            Parallel.For(0, h, y =>
            {
                var fy = Math.Clamp((y + 0.5f) / sub - 0.5f, 0, lh - 1);
                var y0 = (int)fy;
                var y1 = Math.Min(y0 + 1, lh - 1);
                var ty = fy - y0;
                for (var x = 0; x < w; x++)
                {
                    var fx = Math.Clamp((x + 0.5f) / sub - 0.5f, 0, lw - 1);
                    var x0 = (int)fx;
                    var x1 = Math.Min(x0 + 1, lw - 1);
                    var tx = fx - x0;
                    int k00 = y0 * lw + x0, k01 = y0 * lw + x1, k10 = y1 * lw + x0, k11 = y1 * lw + x1;
                    float L(float[] m) => (m[k00] * (1 - tx) + m[k01] * tx) * (1 - ty) + (m[k10] * (1 - tx) + m[k11] * tx) * ty;
                    var i = y * w + x;
                    p[i] = Math.Clamp(L(ma0) * I[0][i] + L(ma1) * I[1][i] + L(ma2) * I[2][i] + L(mb), 0, 1);
                }
            });
        }
        var data = new byte[n];
        for (var i = 0; i < n; i++) data[i] = (byte)(p[i] * 255 + 0.5f);
        return new AiMaskMap(data, w, h);
    }

    /// <summary>Averages sub×sub blocks (the last ones may be partial).</summary>
    static float[] Down(float[] src, int w, int h, int sub)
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

    static double Smooth(double t)
    {
        t = Math.Clamp(t, 0, 1);
        return t * t * (3 - 2 * t);
    }

    /// <summary>Mean over a (2r+1)² window, clipped at the borders: running sums along rows, then columns.</summary>
    static float[] Box(float[] src, int w, int h, int r)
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

    AiMaskMap Compute(string path, ModelInfo model)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        // The input's size: what the model fixes, else (a dynamic export, like depth) the photo's aspect with the
        // short side at model.Input and both sides a multiple of 14 (the ViT patch).
        var meta = Session(model).Session.InputMetadata.Values.First().Dimensions;
        var fixedSize = meta.Length == 4 && meta[2] > 0 && meta[3] > 0;
        // Decoded just big enough: a fixed input's long side, or room for a 3:1 panorama's at the short side's size.
        var src = Renderer.Load(path, fixedSize ? Math.Max(meta[2], meta[3]) : model.Input * 3);
        int tw, th;
        if (fixedSize)
            (th, tw) = (meta[2], meta[3]);
        else
        {
            var k = (double)model.Input / Math.Min(src.Width, src.Height);
            (tw, th) = (Math.Max(14, (int)Math.Round(src.Width * k / 14) * 14), Math.Max(14, (int)Math.Round(src.Height * k / 14) * 14));
        }
        using var img = src.ToImage();
        using var sized = img.Resize((double)tw / img.Width, vscale: (double)th / img.Height, kernel: Enums.Kernel.Linear);
        var px = Pixels.From(sized);
        var (w, h) = (px.Width, px.Height); // tw×th, give or take rounding
        var input = new DenseTensor<float>([1, 3, th, tw]);
        ReadOnlySpan<float> mean = [0.485f, 0.456f, 0.406f];
        ReadOnlySpan<float> std = [0.229f, 0.224f, 0.225f];
        for (var y = 0; y < th; y++)
            for (var x = 0; x < tw; x++)
            {
                var k = (Math.Min(y, h - 1) * w + Math.Min(x, w - 1)) * 3;
                for (var c = 0; c < 3; c++)
                    input[0, c, y, x] = (px.Data[k + c] / 65535f - mean[c]) / std[c];
            }

        var tPrep = sw.ElapsedMilliseconds;
        var gate = _gates.GetOrAdd(model.Id, _ => new SemaphoreSlim(1));
        gate.Wait();
        try
        {
            var (session, provider) = Session(model);
            var name = session.InputMetadata.Keys.First();
            var tLoad = sw.ElapsedMilliseconds;
            IDisposableReadOnlyCollection<DisposableNamedOnnxValue> run;
            try
            {
                run = session.Run([Input(session, name, input)]);
            }
            catch (OnnxRuntimeException e) when (provider == "DirectML")
            {
                // A GPU that can't (driver, memory): this model goes on the CPU from now on.
                log.LogWarning(e, "{Model} failed on DirectML; using the CPU", model.Id);
                try { File.WriteAllText(CpuOnlyMarker(model), $"{DateTime.UtcNow:O} {e.Message}"); } catch (IOException) { }
                _sessions.TryRemove(model.Id, out var old);
                if (old is { IsValueCreated: true }) old.Value.Session.Dispose();
                (session, provider) = Session(model);
                run = session.Run([Input(session, name, input)]);
            }
            using var results = run;
            var tRun = sw.ElapsedMilliseconds;
            // The first output is the final mask: U²-Net (sky) has seven — the fused one first, then the coarser
            // side outputs it was trained with (VGGT reads the first too); this BiRefNet export has just the one.
            var (values, dims) = Output(results.First());
            var (oh, ow) = (dims[^2], dims[^1]);
            var data = new byte[ow * oh];
            if (model.Output == "sigmoid")
                for (var i = 0; i < data.Length; i++)
                    data[i] = (byte)Math.Clamp((int)(255 / (1 + Math.Exp(-values[i])) + 0.5), 0, 255);
            else if (model.Output == "depth")
            {
                // Relative inverse depth on no fixed scale: stretched between its 1st and 99th percentiles, so a
                // few odd pixels don't squash the rest. Near = 1.
                var sorted = (float[])values.Clone();
                Array.Sort(sorted);
                var lo = sorted[(int)(sorted.Length * 0.01)];
                var hi = sorted[(int)(sorted.Length * 0.99)];
                var range = Math.Max(hi - lo, 1e-6f);
                for (var i = 0; i < data.Length; i++)
                    data[i] = (byte)Math.Clamp((int)((values[i] - lo) / range * 255 + 0.5f), 0, 255);
            }
            else
                for (var i = 0; i < data.Length; i++)
                    data[i] = (byte)Math.Clamp((int)(values[i] * 255 + 0.5f), 0, 255);
            log.LogInformation("{Model} on {Provider}: prepare {Prep} ms, session {Load} ms, run {Run} ms, output {Out} ms (raw {Lo:0.###} to {Hi:0.###})",
                model.Id, provider, tPrep, tLoad - tPrep, tRun - tLoad, sw.ElapsedMilliseconds - tRun, values.Min(), values.Max());
            return new AiMaskMap(data, ow, oh);
        }
        finally
        {
            gate.Release();
        }
    }
}
