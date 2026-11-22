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

    string FileOf(string fingerprint, ModelInfo m) => Path.Combine(_dir, $"{fingerprint}-{m.Id}.png");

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
                map = Compute(path, model);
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
    AiMaskMap Compute(string path, ModelInfo model)
    {
        var s = model.Input;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var src = Renderer.Load(path, s);
        using var img = src.ToImage();
        using var square = img.Resize((double)s / img.Width, vscale: (double)s / img.Height, kernel: Enums.Kernel.Linear);
        var px = Pixels.From(square);
        var (w, h) = (px.Width, px.Height); // s×s, give or take rounding
        var input = new DenseTensor<float>([1, 3, s, s]);
        ReadOnlySpan<float> mean = [0.485f, 0.456f, 0.406f];
        ReadOnlySpan<float> std = [0.229f, 0.224f, 0.225f];
        for (var y = 0; y < s; y++)
            for (var x = 0; x < s; x++)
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
