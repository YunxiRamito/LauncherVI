using System.Text.Json.Nodes;

namespace LauncherVI.Mcp;

internal readonly record struct McpToolResult(JsonNode Payload, bool IsError = false)
{
    internal static McpToolResult Ok(JsonNode payload) => new(payload, IsError: false);

    internal static McpToolResult Fail(string code, string message, JsonObject? details = null)
    {
        var obj = new JsonObject
        {
            ["ok"] = false,
            ["error"] = code,
            ["message"] = message
        };
        if (details is not null)
            obj["details"] = details;
        return new McpToolResult(obj, IsError: true);
    }
}
