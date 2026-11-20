using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;

namespace Yape.Host.Hosting;

/// <summary>
/// Server → UI notifications over the one WebSocket (/ws): scan progress, "the photos of folder 3
/// changed", thumbnail progress — later Claude's changes. Fire and forget: a UI that missed one re-reads
/// state on reconnect, so nothing here needs to be reliable or ordered across types.
/// </summary>
public sealed class Events(ILogger<Events> log)
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    readonly ConcurrentDictionary<Guid, Client> _clients = new();

    sealed class Client(WebSocket socket)
    {
        public WebSocket Socket { get; } = socket;
        // WebSocket allows one send at a time; events can come from several threads.
        public SemaphoreSlim SendLock { get; } = new(1, 1);
    }

    public void Publish(object message)
    {
        if (_clients.IsEmpty) return;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, Json);
        foreach (var (id, client) in _clients) _ = SendAsync(id, client, bytes);
    }

    async Task SendAsync(Guid id, Client client, byte[] bytes)
    {
        await client.SendLock.WaitAsync();
        try
        {
            if (client.Socket.State == WebSocketState.Open)
                await client.Socket.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
        }
        catch (Exception e) when (e is WebSocketException or ObjectDisposedException)
        {
            _clients.TryRemove(id, out _);
        }
        finally
        {
            client.SendLock.Release();
        }
    }

    public async Task Handle(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest)
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
        var id = Guid.NewGuid();
        _clients[id] = new Client(socket);
        try
        {
            // The UI never sends anything that matters; reading is how we notice it went away.
            var buffer = new byte[1024];
            while (socket.State == WebSocketState.Open)
            {
                var r = await socket.ReceiveAsync(buffer, ctx.RequestAborted);
                if (r.MessageType == WebSocketMessageType.Close) break;
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException)
        {
            log.LogDebug("Event socket closed: {Message}", e.Message);
        }
        finally
        {
            _clients.TryRemove(id, out _);
        }
    }
}
