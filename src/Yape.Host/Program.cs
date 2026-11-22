using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Velopack;
using Yape.Host.Culling;
using Yape.Host.Develop;
using Yape.Host.Hosting;
using Yape.Host.Library;
using Yape.Host.Mcp;

namespace Yape.Host;

public static class Program
{
    // Photino (WebView2 on Windows) needs the UI thread to be STA, which top-level statements can't declare.
    [STAThread]
    public static void Main(string[] args)
    {
        // The installer's hooks (shortcuts on install, cleanup on uninstall) run the app with special
        // arguments and exit here; a normal start passes straight through. Nothing to do when not installed.
        VelopackApp.Build().Run();

        // Editing allocates big pixel buffers at slider speed; a blocking full GC mid-drag is a visible hitch.
        System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency;
        // The renderer's row-parallel passes run on the thread pool; starting with a thread per core means a
        // slider drag never waits for the pool to grow (it adds threads slowly, on purpose, for servers).
        ThreadPool.GetMinThreads(out var workers, out var io);
        ThreadPool.SetMinThreads(Math.Max(workers, Environment.ProcessorCount * 2), io);

        // YAPE_HEADLESS=1: no window, serve on a fixed port and print the URL (for browser-based debugging).
        // YAPE_DEV_URL=http://localhost:4200: the window loads `ng serve`, which proxies /api and /ws to us.
        // 5189, not yadbc's 5179, so both can run in dev mode side by side.
        var headless = Environment.GetEnvironmentVariable("YAPE_HEADLESS") == "1";
        var devUrl = Environment.GetEnvironmentVariable("YAPE_DEV_URL")?.TrimEnd('/');
        var fixedPort = int.TryParse(Environment.GetEnvironmentVariable("YAPE_PORT"), out var p) ? p
            : headless || devUrl is not null ? 5189
            : 0;

        // The UI (wwwroot) resolves against the content root, which defaults to the working directory: a
        // published / installed yape started from anywhere else (a taskbar pin, a terminal) would serve a
        // blank page. Next to the exe when it's there; `dotnet run` keeps the project folder.
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = Directory.Exists(Path.Combine(AppContext.BaseDirectory, "wwwroot")) ? AppContext.BaseDirectory : null,
        });
        // The MCP endpoint gets its own fixed port; if another yape instance holds it, this one runs without MCP.
        var mcpPort = McpState.ConfiguredPort();
        var mcpListening = McpState.PortIsFree(mcpPort);

        // Loopback only, never 0.0.0.0: this process reads your photo folders.
        builder.WebHost.UseKestrel(o =>
        {
            o.Listen(IPAddress.Loopback, fixedPort);
            if (mcpListening) o.Listen(IPAddress.Loopback, mcpPort);
        });
        builder.Services.ConfigureHttpJsonOptions(o =>
            o.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase)));
        builder.Services.AddSingleton<LocalSecurity>();
        builder.Services.AddSingleton<Updates>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<Updates>());
        builder.Services.AddSingleton<Events>();
        builder.Services.AddSingleton(new Catalog(Path.Combine(AppPaths.DataDir, "yape.db")));
        builder.Services.AddSingleton<LibraryStore>();
        builder.Services.AddSingleton<Thumbnails>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<Thumbnails>());
        builder.Services.AddSingleton<MarksStore>();
        builder.Services.AddSingleton<MarksService>();
        builder.Services.AddSingleton<RecipeService>();
        builder.Services.AddSingleton<SecretStore>();
        builder.Services.AddSingleton<McpState>();
        builder.Services.AddSingleton<ClaudeLog>();
        // Stateless: every MCP request stands alone — nothing to keep per client between tool calls.
        builder.Services.AddMcpServer(o =>
            {
                o.ServerInfo = new() { Name = "yape", Version = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "0.0.0" };
                o.ServerInstructions = YapeTools.Instructions;
            })
            .WithHttpTransport(o => o.Stateless = true).WithTools<YapeTools>();
        builder.Services.AddSingleton<Analyzer>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<Analyzer>());
        builder.Services.AddSingleton<Sidecars>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<Sidecars>());
        builder.Services.AddSingleton<DevelopStore>();
        builder.Services.AddSingleton<Proxies>();
        builder.Services.AddSingleton<Ai.ModelStore>();
        builder.Services.AddSingleton(sp => new Ai.AiMasks(sp.GetRequiredService<ILogger<Ai.AiMasks>>()));
        builder.Services.AddSingleton<Exporter>();
        builder.Services.AddSingleton<Stitching>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<Stitching>());
        builder.Services.AddHostedService(sp => sp.GetRequiredService<Exporter>());
        builder.Services.AddSingleton<Scanner>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<Scanner>());

        var app = builder.Build();

        app.UseMiddleware<LocalSecurityMiddleware>();
        app.UseWebSockets();
        app.UseDefaultFiles();
        app.UseStaticFiles();

        app.MapGet("/api/ping", () => Results.Ok(new { ok = true }));
        app.MapUiStateEndpoints();
        app.MapWindowEndpoints();
        app.MapUpdateEndpoints();
        app.MapLibraryEndpoints();
        app.MapCullingEndpoints();
        app.MapDevelopEndpoints();
        app.MapStitchEndpoints();
        Ai.AiEndpoints.MapAiEndpoints(app);
        app.MapMcpSettings();
        app.MapMcp("/mcp");
        app.Map("/ws", (HttpContext ctx, Events events) => events.Handle(ctx));
        app.MapFallbackToFile("index.html");

        app.Start();

        var port = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses
            .Select(a => new Uri(a).Port).First(p => !mcpListening || p != mcpPort);
        var security = app.Services.GetRequiredService<LocalSecurity>();
        security.Port = port;
        app.Services.GetRequiredService<McpState>().Listening = mcpListening;

        // The token travels in the URL fragment: never sent to the server, never logged, read once by the UI.
        var url = $"{devUrl ?? $"http://127.0.0.1:{port}"}/#token={security.Token}";
        var updates = app.Services.GetRequiredService<Updates>();

        if (headless)
        {
            Console.WriteLine($"yape listening — open {url}");
            app.WaitForShutdown();
            app.DisposeAsync().AsTask().GetAwaiter().GetResult();
            updates.ApplyOnExit();
            return;
        }

        DesktopWindow.Run(url);
        app.StopAsync().GetAwaiter().GetResult();
        app.DisposeAsync().AsTask().GetAwaiter().GetResult();
        // Last: a downloaded update is applied once this process has exited (and restarts it if asked).
        updates.ApplyOnExit();
    }
}
