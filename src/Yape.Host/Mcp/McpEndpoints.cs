namespace Yape.Host.Mcp;

public static class McpEndpoints
{
    public sealed record EnableRequest(bool Enabled);

    /// <summary>The UI's MCP dialog and Claude pill (on the UI port, behind the UI token).</summary>
    public static void MapMcpSettings(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/mcp");

        api.MapGet("/", (McpState mcp) => Status(mcp));

        api.MapPut("/", (EnableRequest req, McpState mcp) =>
        {
            mcp.SetEnabled(req.Enabled);
            return Status(mcp);
        });

        api.MapPost("/token", (McpState mcp) =>
        {
            mcp.RegenerateToken();
            return Status(mcp);
        });

        // What Claude changed this session, and undoing the most recent change.
        app.MapGet("/api/claude", (ClaudeLog log) => new { status = log.Status(), touched = log.Touched() });
        app.MapPost("/api/claude/undo", (ClaudeLog log) =>
            log.UndoLast() is { } undone ? Results.Ok(new { undone }) : Results.NotFound(new { error = "Nothing of Claude's to undo." }));
    }

    static IResult Status(McpState mcp) => Results.Ok(new
    {
        enabled = mcp.Enabled,
        listening = mcp.Listening,
        port = mcp.Port,
        url = mcp.Url,
        token = mcp.Token,
        // Ready to paste into a terminal.
        command = $"claude mcp add --transport http yape {mcp.Url} --header \"Authorization: Bearer {mcp.Token}\"",
    });
}
