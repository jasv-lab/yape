using System.Collections.Concurrent;
using System.Security.Cryptography;
using Yape.Host.Hosting;

namespace Yape.Host.Ai;

/// <summary>
/// A segmentation model yape can use for AI masks (docs/design.md §6, *Local adjustments*). Downloaded on first
/// use — never bundled — from a URL pinned to one upstream commit, and checked against its SHA-256, so what runs
/// is exactly the file whose licence was checked.
/// </summary>
public sealed record ModelInfo(
    string Id,
    string Name,
    string File,
    string Url,
    long Size,
    string Sha256,
    string License,
    string Source,
    /// <summary>The square input the model takes (the photo is squeezed to it, as upstream does).</summary>
    int Input,
    /// <summary>"sigmoid": the output is logits; "probability": it's 0…1 already; "depth": relative inverse depth, any scale.</summary>
    string Output,
    /// <summary>Tried on the GPU (DirectML, Windows) — only where that was seen to work.</summary>
    bool Gpu);

public sealed record ModelStatus(string Id, string Name, long Size, string License, string Source, bool Ready, long? Downloading);

/// <summary>The models, where they live (%LocalAppData%\yape\models), and downloading them with progress events.</summary>
public sealed class ModelStore(Events events, ILogger<ModelStore> log)
{
    public static readonly ModelInfo[] All =
    [
        // BiRefNet lite in half precision. Measured on an Intel Arc iGPU (DirectML): 1.4–1.6 s a photo, where the
        // fp32 export hung the device (DXGI_ERROR_DEVICE_HUNG); on the CPU the same 9–14 s as fp32; masks within
        // a few levels of fp32's, on edges. So one subject model for every machine, and half the download.
        new("birefnet-lite-fp16", "Subject (BiRefNet lite)", "birefnet-lite-fp16.onnx",
            "https://huggingface.co/onnx-community/BiRefNet_lite-ONNX/resolve/de15b22ba131738a16dff04aab8bdf8dc32e3ac1/onnx/model_fp16.onnx",
            114_538_221, "d39b897ceb16ae654c1731f3dba0cf9b368d9cae74b5a57459b455cc8bfec402",
            "MIT", "github.com/ZhengPeng7/BiRefNet", 1024, "sigmoid", Gpu: true),
        // Depth Anything V2 Small, fp16 (the Small model is Apache-2.0; Base/Large/Giant are CC-BY-NC-4.0, so not those).
        // Takes the photo's own aspect (sides a multiple of 14, the short one 518), answers relative inverse depth.
        new("depth-anything-v2-small-fp16", "Depth (Depth Anything V2 Small)", "depth-anything-v2-small-fp16.onnx",
            "https://huggingface.co/onnx-community/depth-anything-v2-small/resolve/4472b7362082ad9968fee890ca0f1e5aca36b93d/onnx/model_fp16.onnx",
            49_642_442, "2df6223f206b5164e21f664ace61dabeb9bb6a49b8b5a3e00510b4807d0f5b04",
            "Apache-2.0", "github.com/DepthAnything/Depth-Anything-V2", 518, "depth", Gpu: true),
        new("skyseg", "Sky (U²-Net sky segmentation)", "skyseg.onnx",
            "https://huggingface.co/JianyuanWang/skyseg/resolve/3ba8c6df1d9ba9ff26f637c7ba9568ac11a9aa7f/skyseg.onnx",
            175_997_079, "ab9c34c64c3d821220a2886a4a06da4642ffa14d5b30e8d5339056a089aa1d39",
            // VGGT stretches this output min–max; but it's a probability already, and stretching turns a photo
            // without sky (max 0.006) into a full-strength mask of noise.
            "MIT", "github.com/xiongzhu666/Sky-Segmentation-and-Post-processing", 320, "probability", Gpu: true),
    ];

    /// <summary>Which model draws which AI mask kind.</summary>
    public static ModelInfo ForKind(string kind) => kind switch
    {
        Develop.Mask.Subject => Get("birefnet-lite-fp16")!,
        Develop.Mask.Sky => Get("skyseg")!,
        Depth => Get("depth-anything-v2-small-fp16")!,
        _ => throw new ArgumentException($"No model for '{kind}'."),
    };

    /// <summary>Not a mask kind: the depth map background blur works from, made and cached the same way.</summary>
    public const string Depth = "depth";

    public static ModelInfo? Get(string id) => All.FirstOrDefault(m => m.Id == id);

    /// <summary>This instance's models: where downloads go, and the first place looked.</summary>
    public static string Folder { get; } = Path.Combine(Path.GetDirectoryName(AppPaths.CacheDir)!, "models");

    /// <summary>
    /// A test instance (YAPE_DATA_DIR) also reads the real app's models, so it doesn't download 340 MB again —
    /// read-only: nothing is ever written there from a test instance.
    /// </summary>
    public static string? FallbackFolder { get; } =
        AppPaths.IsOverridden ? Path.Combine(AppPaths.DefaultLocalDir, "models") : null;

    /// <summary>Where the model is read from: this instance's copy if it has one, else the fallback's.</summary>
    public static string PathOf(ModelInfo m) => Locate(m, Folder, FallbackFolder);

    /// <summary>This instance's own path for the model — the only place it's written (download, markers).</summary>
    public static string OwnPathOf(ModelInfo m) => Path.Combine(Folder, m.File);

    public static bool IsReady(ModelInfo m) => File.Exists(PathOf(m));

    public static string Locate(ModelInfo m, string folder, string? fallback)
    {
        var own = Path.Combine(folder, m.File);
        if (File.Exists(own) || fallback is null) return own;
        var shared = Path.Combine(fallback, m.File);
        return File.Exists(shared) ? shared : own;
    }

    static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    readonly ConcurrentDictionary<string, (Task Task, long Done)> _downloads = new();

    public IEnumerable<ModelStatus> Status() => All.Select(StatusOf);

    public ModelStatus StatusOf(ModelInfo m) => new(m.Id, m.Name, m.Size, m.License, m.Source, IsReady(m),
        _downloads.TryGetValue(m.Id, out var d) ? d.Done : null);

    /// <summary>Starts downloading (or joins the download already running); progress goes out as `model` events.</summary>
    public Task DownloadAsync(ModelInfo m)
    {
        if (IsReady(m)) return Task.CompletedTask;
        return _downloads.GetOrAdd(m.Id, _ => (Task.Run(() => Download(m)), 0)).Task;
    }

    async Task Download(ModelInfo m)
    {
        Directory.CreateDirectory(Folder);
        var part = OwnPathOf(m) + ".part";
        try
        {
            log.LogInformation("Downloading model {Model} ({Size} bytes) from {Url}", m.Id, m.Size, m.Url);
            using var res = await Http.GetAsync(m.Url, HttpCompletionOption.ResponseHeadersRead);
            res.EnsureSuccessStatusCode();
            await using var src = await res.Content.ReadAsStreamAsync();
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long done = 0;
            var lastEvent = Environment.TickCount64;
            await using (var dst = File.Create(part))
            {
                var buf = new byte[1 << 20];
                int n;
                while ((n = await src.ReadAsync(buf)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n));
                    sha.AppendData(buf, 0, n);
                    done += n;
                    _downloads[m.Id] = (_downloads[m.Id].Task, done);
                    if (Environment.TickCount64 - lastEvent > 250)
                    {
                        lastEvent = Environment.TickCount64;
                        events.Publish(new { type = "model", id = m.Id, name = m.Name, done, total = m.Size });
                    }
                }
            }
            var hash = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            if (done != m.Size || hash != m.Sha256)
                throw new InvalidOperationException($"The download of {m.Name} didn't match (size {done}, SHA-256 {hash[..12]}…); not used.");
            File.Move(part, OwnPathOf(m), overwrite: true);
            log.LogInformation("Model {Model} ready", m.Id);
            events.Publish(new { type = "model", id = m.Id, name = m.Name, done, total = m.Size, ready = true });
        }
        catch (Exception e)
        {
            log.LogWarning(e, "Model {Model} download failed", m.Id);
            events.Publish(new { type = "model", id = m.Id, name = m.Name, done = 0, total = m.Size, error = e.Message });
            throw;
        }
        finally
        {
            try { File.Delete(part); } catch (IOException) { }
            _downloads.TryRemove(m.Id, out _);
        }
    }
}
