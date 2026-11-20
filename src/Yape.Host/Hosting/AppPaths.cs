namespace Yape.Host.Hosting;

/// <summary>
/// Data (catalog, settings — worth backing up) roams; caches (thumbnails, proxies — rebuilt on demand)
/// stay local. YAPE_DATA_DIR moves both, for a throwaway test instance.
/// </summary>
public static class AppPaths
{
    static readonly string? Override = Environment.GetEnvironmentVariable("YAPE_DATA_DIR");

    public static string DataDir { get; } = Directory.CreateDirectory(
        Override ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "yape")).FullName;

    public static string CacheDir { get; } = Directory.CreateDirectory(
        Override is not null
            ? Path.Combine(Override, "cache")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "yape", "cache")).FullName;
}
