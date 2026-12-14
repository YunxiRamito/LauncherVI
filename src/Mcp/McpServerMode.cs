using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LauncherVI.Engine;

namespace LauncherVI.Mcp;

/// <summary>
/// Pure stdio newline-delimited JSON-RPC 2.0 MCP server mode (<c>LauncherVI.exe --mcp</c>).
/// Zero TCP ports, zero WinUI/XAML initialization, zero external NuGet dependencies.
/// </summary>
internal static class McpServerMode
{
    internal const string Switch = "--mcp";
    private const string DefaultProtocolVersion = "2025-03-26";
    private static readonly string[] SupportedProtocolVersions = ["2025-03-26", "2024-11-05"];
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    internal static readonly JsonSerializerOptions CompactJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        MaxDepth = 32,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
    };

    internal static bool IsRequest(string[] args) =>
        args.Length > 0 && string.Equals(args[0], Switch, StringComparison.Ordinal);

    internal static int Run(string[] args)
    {
        _ = args;
        try
        {
            // Capture raw standard streams BEFORE redirecting Console.Out so no library or
            // accidental Console.WriteLine can ever pollute the JSON-RPC stdout channel.
            using var rawInput = Console.OpenStandardInput();
            using var rawOutput = Console.OpenStandardOutput();
            using var stderr = new StreamWriter(Console.OpenStandardError(), Utf8NoBom) { AutoFlush = true };

            Console.SetOut(stderr);

            try
            {
                LauncherRuntime.Start();
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                stderr.WriteLine($"[launcher-vi-mcp] LauncherRuntime.Start warning: {error.Message}");
            }

            using var reader = new StreamReader(rawInput, Utf8NoBom, detectEncodingFromByteOrderMarks: true, bufferSize: 8192, leaveOpen: true);
            using var writer = new StreamWriter(rawOutput, Utf8NoBom, bufferSize: 8192, leaveOpen: true)
            {
                AutoFlush = false,
                NewLine = "\n",
            };

            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
            };

            RunLoopAsync(reader, writer, stderr, cts.Token).GetAwaiter().GetResult();
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            try
            {
                Console.Error.WriteLine($"[launcher-vi-mcp] Fatal error: {error}");
            }
            catch
            {
                // Ignore stderr failure on shutdown.
            }
            return 1;
        }
    }

    internal static async Task RunLoopAsync(
        TextReader reader,
        TextWriter writer,
        TextWriter stderr,
        CancellationToken cancellation)
    {
        var line = new StringBuilder(8192);
        char[] buffer = new char[8192];
        bool tooLarge = false;
        while (!cancellation.IsCancellationRequested)
        {
            int count;
            try { count = await reader.ReadAsync(buffer.AsMemory(), cancellation).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (IOException) { break; }
            if (count == 0)
            {
                if (tooLarge || line.Length != 0) await CompleteLineAsync().ConfigureAwait(false);
                break;
            }
            int start = 0;
            while (start < count)
            {
                int end = Array.IndexOf(buffer, '\n', start, count - start);
                int length = (end < 0 ? count : end) - start;
                if (!tooLarge && length > MaxRequestCharacters - line.Length)
                {
                    tooLarge = true;
                    line.Clear();
                }
                if (!tooLarge) line.Append(buffer, start, length);
                if (end < 0) break;
                await CompleteLineAsync().ConfigureAwait(false);
                start = end + 1;
            }
        }

        async Task CompleteLineAsync()
        {
            string? response = tooLarge ? RequestTooLarge() :
                await HandleMessageAsync(line.ToString(), stderr, cancellation).ConfigureAwait(false);
            line.Clear();
            tooLarge = false;
            if (response is null) return;
            await writer.WriteLineAsync(response.AsMemory(), cancellation).ConfigureAwait(false);
            await writer.FlushAsync(cancellation).ConfigureAwait(false);
        }
    }

    private const int MaxRequestCharacters = 512 * 1024;
    private static string RequestTooLarge() => SerializeError(null, -32600, "The request exceeds the local MCP input limit.");

    internal static async Task<string?> HandleMessageAsync(
        string rawLine,
        TextWriter stderr,
        CancellationToken cancellation)
    {
        if (rawLine.Length > MaxRequestCharacters) return RequestTooLarge();
        if (string.IsNullOrWhiteSpace(rawLine)) return null;

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(rawLine, documentOptions: new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException error)
        {
            return SerializeError(null, -32700, $"Parse error: {error.Message}");
        }

        if (parsed is not JsonObject request)
            return SerializeError(null, -32600, "Invalid Request: expected JSON object.");

        bool hasId = request.TryGetPropertyValue("id", out JsonNode? idNode);
        if (hasId && idNode is not null && idNode is not JsonValue)
            return SerializeError(null, -32600, "Invalid Request: 'id' must be a string, number, or null.");

        string? jsonrpc = request["jsonrpc"]?.GetValue<string>();
        if (!string.Equals(jsonrpc, "2.0", StringComparison.Ordinal))
            return hasId ? SerializeError(idNode, -32600, "Invalid Request: 'jsonrpc' must be \"2.0\".") : null;

        string? method = null;
        if (request["method"] is JsonValue methodVal && methodVal.TryGetValue(out string? m))
            method = m;
        if (string.IsNullOrWhiteSpace(method))
            return hasId ? SerializeError(idNode, -32600, "Invalid Request: missing 'method'.") : null;

        JsonObject? @params = null;
        if (request.TryGetPropertyValue("params", out JsonNode? paramsNode) && paramsNode is not null)
        {
            if (paramsNode is not JsonObject obj)
                return hasId ? SerializeError(idNode, -32602, "Invalid params: expected JSON object.") : null;
            @params = obj;
        }

        // Notifications (no id): handle silently without writing a response.
        if (!hasId)
        {
            if (string.Equals(method, "notifications/initialized", StringComparison.Ordinal) ||
                string.Equals(method, "notifications/cancelled", StringComparison.Ordinal))
                return null;
            return null;
        }

        try
        {
            return method switch
            {
                "initialize" => HandleInitialize(idNode, @params),
                "notifications/initialized" => SerializeResult(idNode, new JsonObject()),
                "ping" => SerializeResult(idNode, new JsonObject()),
                "tools/list" => SerializeResult(idNode, new JsonObject
                {
                    ["tools"] = McpToolExecutor.ListStdioTools()
                }),
                "tools/call" => await HandleToolsCallAsync(idNode, @params, cancellation).ConfigureAwait(false),
                _ => SerializeError(idNode, -32601, $"Method not found: {method}"),
            };
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            stderr.WriteLine($"[launcher-vi-mcp] Unhandled error in {method}: {error}");
            return SerializeError(idNode, -32603, $"Internal error: {error.Message}");
        }
    }

    private static string HandleInitialize(JsonNode? idNode, JsonObject? @params)
    {
        string requestedVersion = string.Empty;
        if (@params?["protocolVersion"] is JsonValue verVal && verVal.TryGetValue(out string? v) && !string.IsNullOrWhiteSpace(v))
            requestedVersion = v.Trim();

        string negotiated = SupportedProtocolVersions.Contains(requestedVersion, StringComparer.Ordinal)
            ? requestedVersion
            : DefaultProtocolVersion;

        var result = new JsonObject
        {
            ["protocolVersion"] = negotiated,
            ["capabilities"] = new JsonObject
            {
                ["tools"] = new JsonObject
                {
                    ["listChanged"] = false
                }
            },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = "launcher-vi",
                ["version"] = LauncherBuildInfo.DisplayVersion
            }
        };
        return SerializeResult(idNode, result);
    }

    private static async Task<string> HandleToolsCallAsync(
        JsonNode? idNode,
        JsonObject? @params,
        CancellationToken cancellation)
    {
        if (@params is null)
            return SerializeError(idNode, -32602, "Invalid params: missing tool call parameters.");

        string? toolName = null;
        if (@params["name"] is JsonValue nameVal && nameVal.TryGetValue(out string? n))
            toolName = n?.Trim();

        if (string.IsNullOrWhiteSpace(toolName))
            return SerializeError(idNode, -32602, "Invalid params: missing tool 'name'.");

        if (!McpToolDefinitions.IsKnownTool(toolName))
            return SerializeError(idNode, -32602, $"Unknown tool: {toolName}");

        JsonObject arguments;
        if (@params.TryGetPropertyValue("arguments", out JsonNode? argsNode) && argsNode is not null)
        {
            if (argsNode is not JsonObject argsObj)
                return SerializeError(idNode, -32602, "Invalid params: 'arguments' must be a JSON object.");
            arguments = argsObj;
        }
        else
        {
            arguments = new JsonObject();
        }

        McpToolResult toolResult = await McpToolExecutor.ExecuteAsync(toolName, arguments, cancellation).ConfigureAwait(false);
        string payloadText = toolResult.Payload.ToJsonString(CompactJson);

        var resultObj = new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = payloadText
                }
            }
        };
        if (toolResult.IsError)
            resultObj["isError"] = true;

        return SerializeResult(idNode, resultObj);
    }

    private static string SerializeResult(JsonNode? idNode, JsonNode result)
    {
        var envelope = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = idNode?.DeepClone(),
            ["result"] = result
        };
        return envelope.ToJsonString(CompactJson);
    }

    private static string SerializeError(JsonNode? idNode, int code, string message)
    {
        var envelope = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = idNode?.DeepClone(),
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message
            }
        };
        return envelope.ToJsonString(CompactJson);
    }
}
