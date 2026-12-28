using System.Diagnostics;
using System.Text.Json.Nodes;
using Cloakwing.Client;

// ------------------------------------------------------------------------------------------------
// Cloakwing MCP server.
// A thin client over the local service (named pipe). Exposes 5 tools (4 in an installed copy:
// restoring original values is never offered to AI clients there; see VaultGuard) to any MCP-capable client
// (Claude Desktop / Claude Code, ChatGPT MCP connectors, Copilot Studio, Gemini CLI, VS Code).
//
// The tool *handlers* in McpTools are the substantive part. The MCP stdio transport (newline-
// delimited JSON-RPC 2.0) is implemented below with no external SDK dependency.
// ------------------------------------------------------------------------------------------------

var client = new LocalServiceClient();

// The engine (Sa.Host.exe) sits next to this server. A Claude plugin has no installer to start it
// at sign-in, so this server starts it when it is not already running (the app may have started
// one already: it is shared). Start it now, so the name model is loaded by the first tool call.
var engine = new EngineLauncher(client);
_ = Task.Run(engine.EnsureRunningAsync);

// Tool metadata (MCP tools/list schema). See docs/05-local-service-api-and-mcp.md §4.
var tools = new JsonArray(
    Tool("mask_text", "Mask sensitive entities in text. Returns masked text and a session id for later rehydration.",
        new JsonObject { ["text"] = Str("Text to mask."), ["policy"] = Str("Policy name (default: default-hipaa)."),
                         ["mask_style"] = Str("Placeholder style: token | realistic.") },
        new[] { "text" }),
    Tool("mask_file", "Mask/redact a local file. PDFs/images are destructively redacted; documents return a masked copy plus an optional pseudonymized text extract.",
        new JsonObject { ["path"] = Str("Absolute path to the file."), ["policy"] = Str("Policy name."),
                         ["include_text_extract"] = Bool("Also return a pseudonymized text extract.") },
        new[] { "path" }),
    Tool("rehydrate", "Restore original values in a masked text into a file on this computer. Returns the file path only; the restored text is never returned.",
        new JsonObject { ["text"] = Str("Masked text."), ["session_id"] = Str("Session id from mask_text/mask_file.") },
        new[] { "text", "session_id" }),
    Tool("list_detections", "List detections for a session, including source layer (rules/bert_lite/ocr) and OCR confidence.",
        new JsonObject { ["session_id"] = Str("Session id.") },
        new[] { "session_id" }),
    Tool("get_policy", "Return the active policy definition and its version/fingerprint.",
        new JsonObject { ["policy"] = Str("Policy name (optional).") },
        Array.Empty<string>()),
    Tool("licence_status", "Show the Cloakwing plan on this computer: free tokens used and left (the first 1,000,000 are free), or the subscription and its paid-through date.",
        new JsonObject(), Array.Empty<string>()),
    Tool("activate_licence", "Activate a Cloakwing licence key (starts with CW1.) that the user pasted, for unlimited masking. Only call this with a key the user gave you in this conversation.",
        new JsonObject { ["key"] = Str("The licence key from the user's Cloakwing email or licence page.") },
        new[] { "key" }));

var handlers = new Dictionary<string, Func<JsonNode, Task<JsonObject>>>
{
    ["mask_text"] = a => McpTools.MaskText(client, a),
    ["mask_file"] = a => McpTools.MaskFile(client, a),
    ["rehydrate"] = a => McpTools.Rehydrate(client, a),
    ["list_detections"] = a => McpTools.ListDetections(client, a),
    ["get_policy"] = a => McpTools.GetPolicy(client, a),
    ["licence_status"] = _ => client.CallAsync("licence_status", new JsonObject()),
    ["activate_licence"] = a => client.CallAsync("licence_activate", new JsonObject { ["key"] = a["key"]!.GetValue<string>() }),
};

// An installed copy offers AI clients no way to restore original values: the vault is for the
// person at the keyboard, through the app or the Word/Excel sidebar (the engine refuses this
// server's restore calls too). Development builds keep the tool for testing.
if (VaultGuard.Enforced(AppContext.BaseDirectory))
{
    handlers.Remove("rehydrate");
    foreach (var t in tools.Where(t => (string?)t!["name"] == "rehydrate").ToList()) tools.Remove(t);
}

// ------------------------------------------------------------------------------------------------
// MCP stdio transport: newline-delimited JSON-RPC 2.0 on stdin/stdout (UTF-8, no BOM).
// stdout carries protocol messages ONLY — all diagnostics go to stderr.
// Implemented directly (no SDK dependency) so the server stays a small, auditable thin client.
// ------------------------------------------------------------------------------------------------
string[] supportedProtocolVersions = { "2025-06-18", "2025-03-26", "2024-11-05" };

var utf8 = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
using var stdin = new StreamReader(Console.OpenStandardInput(), utf8);
using var stdout = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true, NewLine = "\n" };

Console.Error.WriteLine("[mcp] Cloakwing MCP server ready on stdio. Tools: " +
                        string.Join(", ", tools.Select(t => t!["name"]!.GetValue<string>())));

while (await stdin.ReadLineAsync() is { } line)
{
    if (string.IsNullOrWhiteSpace(line)) continue;

    JsonObject? msg;
    try { msg = JsonNode.Parse(line) as JsonObject; }
    catch (System.Text.Json.JsonException) { Send(RpcError(null, -32700, "Parse error")); continue; }
    if (msg is null) { Send(RpcError(null, -32600, "Invalid Request")); continue; }

    var id = msg["id"]?.DeepClone();
    var method = msg["method"] is JsonValue mv && mv.TryGetValue<string>(out var m) ? m : null;
    if (method is null)
    {
        // A response to a request we never sent, or a malformed message.
        if (id is not null && !msg.ContainsKey("result") && !msg.ContainsKey("error"))
            Send(RpcError(id, -32600, "Invalid Request"));
        continue;
    }
    if (id is null) continue; // notification (e.g. notifications/initialized) — no reply.

    try
    {
        switch (method)
        {
            case "initialize":
                var requested = msg["params"]?["protocolVersion"] is JsonValue pv && pv.TryGetValue<string>(out var v) ? v : null;
                Send(RpcResult(id, new JsonObject
                {
                    ["protocolVersion"] = requested is not null && supportedProtocolVersions.Contains(requested)
                        ? requested : supportedProtocolVersions[0],
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = "cloakwing-mcp", ["version"] = "1.0.0" },
                }));
                break;

            case "ping":
                Send(RpcResult(id, new JsonObject()));
                break;

            case "tools/list":
                Send(RpcResult(id, new JsonObject { ["tools"] = tools.DeepClone() }));
                break;

            case "tools/call":
                Send(await CallToolAsync(id, msg["params"] as JsonObject));
                break;

            default:
                Send(RpcError(id, -32601, $"Method not found: {method}"));
                break;
        }
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[mcp] internal error handling {method}: {ex}");
        Send(RpcError(id, -32603, "Internal error"));
    }
}

async Task<JsonObject> CallToolAsync(JsonNode id, JsonObject? p)
{
    var name = p?["name"] is JsonValue nv && nv.TryGetValue<string>(out var n) ? n : null;
    if (name == "rehydrate" && !handlers.ContainsKey(name))
        return RpcError(id, -32003, VaultGuard.Refusal);
    if (name is null || !handlers.TryGetValue(name, out var handler))
        return RpcError(id, -32602, $"Unknown tool: {name}");

    var args = p!["arguments"] as JsonObject ?? new JsonObject();

    // Validate required arguments against the tool's own schema before touching the service.
    var schema = tools.First(t => t!["name"]!.GetValue<string>() == name)!["inputSchema"]!;
    var missing = schema["required"]!.AsArray().Select(r => r!.GetValue<string>())
        .Where(r => args[r] is null).ToList();
    if (missing.Count > 0)
        return RpcError(id, -32602, $"Missing required argument(s) for {name}: {string.Join(", ", missing)}");

    try
    {
        JsonObject result;
        try { result = await handler(args); }
        catch (Exception ex) when (ex is TimeoutException or IOException)
        {
            // The engine was down (or had exited): start it and try once more.
            if (!await engine.EnsureRunningAsync()) throw;
            result = await handler(args);
        }
        return RpcResult(id, ToolResult(result.ToJsonString(), isError: false));
    }
    catch (Exception ex) when (ex is TimeoutException or IOException)
    {
        // Tool execution failures are reported in-band (isError) so the model can see and react.
        return RpcResult(id, ToolResult(
            "The Cloakwing local service is not reachable. Start Sa.Host.exe (or the Cloakwing app) and retry.", isError: true));
    }
    catch (Exception ex) when (ex is InvalidOperationException or FormatException)
    {
        // Service-side JSON-RPC error, or an argument of the wrong JSON type.
        return RpcResult(id, ToolResult(ex.Message, isError: true));
    }
}

void Send(JsonObject message) => stdout.WriteLine(message.ToJsonString());

static JsonObject ToolResult(string text, bool isError) => new()
{
    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
    ["isError"] = isError,
};

static JsonObject RpcResult(JsonNode id, JsonObject result) =>
    new() { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result };

static JsonObject RpcError(JsonNode? id, int code, string message) =>
    new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    };

static JsonObject Tool(string name, string description, JsonObject props, string[] required)
{
    var schema = new JsonObject
    {
        ["type"] = "object",
        ["properties"] = props,
        ["required"] = new JsonArray(required.Select(r => (JsonNode)r!).ToArray()),
    };
    return new JsonObject { ["name"] = name, ["description"] = description, ["inputSchema"] = schema };
}

static JsonObject Str(string description) => new() { ["type"] = "string", ["description"] = description };
static JsonObject Bool(string description) => new() { ["type"] = "boolean", ["description"] = description };

/// <summary>
/// Starts the engine next to this server when nothing answers on the pipe. The engine is told to
/// exit with this server (--exit-with), so closing Claude leaves nothing running. If several
/// servers share one engine and its owner exits, the next call here starts a new one.
/// </summary>
public sealed class EngineLauncher(LocalServiceClient client)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<bool> EnsureRunningAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (await AnswersAsync()) return true;
            string exe = Path.Combine(AppContext.BaseDirectory, "Sa.Host.exe");
            if (!File.Exists(exe)) return false;
            try
            {
                // Shell start: the engine must not inherit this server's stdin/stdout (the MCP channel).
                using var _ = Process.Start(new ProcessStartInfo(exe, $"--exit-with {Environment.ProcessId}")
                    { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden });
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                Console.Error.WriteLine($"[mcp] could not start the engine: {ex.Message}");
                return false;
            }
            // Loading the name model takes a few seconds.
            var deadline = DateTime.UtcNow.AddSeconds(45);
            while (DateTime.UtcNow < deadline)
            {
                if (await AnswersAsync()) return true;
                await Task.Delay(250);
            }
            return false;
        }
        finally { _gate.Release(); }
    }

    private async Task<bool> AnswersAsync()
    {
        try { await client.CallAsync("get_info"); return true; }
        catch (Exception ex) when (ex is TimeoutException or IOException or InvalidOperationException) { return false; }
    }
}

/// <summary>MCP tool handlers — thin wrappers over the local service. No engine logic here.</summary>
public static class McpTools
{
    public static Task<JsonObject> MaskText(LocalServiceClient client, JsonNode args) =>
        client.CallAsync("mask_text", new JsonObject
        {
            ["text"] = args["text"]!.GetValue<string>(),
            ["policy"] = args["policy"]?.GetValue<string>() ?? "default-hipaa",
            ["mask_style"] = args["mask_style"]?.GetValue<string>() ?? "token",
        });

    public static Task<JsonObject> MaskFile(LocalServiceClient client, JsonNode args)
    {
        var p = new JsonObject { ["path"] = args["path"]!.GetValue<string>() };
        if (args["policy"] is not null) p["policy"] = args["policy"]!.GetValue<string>();
        if (args["include_text_extract"] is not null) p["include_text_extract"] = args["include_text_extract"]!.GetValue<bool>();
        return client.CallAsync("mask_file", p);
    }

    public static Task<JsonObject> Rehydrate(LocalServiceClient client, JsonNode args) =>
        client.CallAsync("rehydrate.text", new JsonObject
        {
            ["text"] = args["text"]!.GetValue<string>(),
            ["sessionId"] = args["session_id"]!.GetValue<string>(),
        });

    public static Task<JsonObject> ListDetections(LocalServiceClient client, JsonNode args) =>
        client.CallAsync("list_detections", new JsonObject { ["session_id"] = args["session_id"]!.GetValue<string>() });

    public static Task<JsonObject> GetPolicy(LocalServiceClient client, JsonNode args)
    {
        var p = new JsonObject();
        if (args["policy"] is not null) p["policy"] = args["policy"]!.GetValue<string>();
        return client.CallAsync("get_policy", p);
    }
}
