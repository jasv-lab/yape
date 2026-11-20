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
    readonly ConcurrentDictionary<string, Lazy<InferenceSession>> _sessions = new();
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
        var session = _sessions.GetOrAdd(model.Id, _ => new Lazy<InferenceSession>(() =>
        {
            using var options = new Microsoft.ML.OnnxRuntime.SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
            // ONNX Runtime's default (a thread per core) measured best on a hybrid 16-core laptop; this is for trying.
            if (int.TryParse(Environment.GetEnvironmentVariable("YAPE_AI_THREADS"), out var threads) && threads > 0)
                options.IntraOpNumThreads = threads;
            return new InferenceSession(ModelStore.PathOf(model), options);
        })).Value;
        var gate = _gates.GetOrAdd(model.Id, _ => new SemaphoreSlim(1));
        gate.Wait();
        try
        {
            var name = session.InputMetadata.Keys.First();
            var tLoad = sw.ElapsedMilliseconds;
            using var results = session.Run([NamedOnnxValue.CreateFromTensor(name, input)]);
            var tRun = sw.ElapsedMilliseconds;
            // The first output is the final mask: U²-Net (sky) has seven — the fused one first, then the coarser
            // side outputs it was trained with (VGGT reads the first too); this BiRefNet export has just the one.
            var output = results.First().AsTensor<float>();
            var dims = output.Dimensions.ToArray();
            var (oh, ow) = (dims[^2], dims[^1]);
            var values = output.ToArray();
            var data = new byte[ow * oh];
            if (model.Output == "sigmoid")
                for (var i = 0; i < data.Length; i++)
                    data[i] = (byte)Math.Clamp((int)(255 / (1 + Math.Exp(-values[i])) + 0.5), 0, 255);
            else
                for (var i = 0; i < data.Length; i++)
                    data[i] = (byte)Math.Clamp((int)(values[i] * 255 + 0.5f), 0, 255);
            log.LogInformation("{Model}: prepare {Prep} ms, session {Load} ms, run {Run} ms, output {Out} ms (raw {Lo:0.###} to {Hi:0.###})",
                model.Id, tPrep, tLoad - tPrep, tRun - tLoad, sw.ElapsedMilliseconds - tRun, values.Min(), values.Max());
            return new AiMaskMap(data, ow, oh);
        }
        finally
        {
            gate.Release();
        }
    }
}
