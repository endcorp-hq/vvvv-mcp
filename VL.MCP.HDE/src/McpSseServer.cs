using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace VL.MCP;

/// <summary>
/// MCP JSON-RPC 2.0 server with two transports:
///
///   Streamable HTTP (Open WebUI, 2025+ clients):
///     POST /mcp  — synchronous JSON request/response, no session state needed
///
///   HTTP/SSE (legacy clients):
///     GET  /mcp/sse     — SSE stream with 'endpoint' event
///     POST /mcp/message — JSON-RPC messages, response via SSE
/// </summary>
internal class McpSseServer
{
    private readonly Func<string, string, string> _dispatch;
    private readonly ConcurrentDictionary<string, SseSession> _sessions = new();

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented        = false
    };

    public McpSseServer(Func<string, string, string> dispatch) => _dispatch = dispatch;

    // ── Streamable HTTP (POST /mcp) — Open WebUI native format ───────────────

    public async Task HandleStreamableHttpAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        ctx.Response.AddHeader("Access-Control-Allow-Origin", "*");
        ctx.Response.AddHeader("Access-Control-Allow-Methods", "POST, OPTIONS");
        ctx.Response.AddHeader("Access-Control-Allow-Headers", "Content-Type, Authorization, Accept");

        if (ctx.Request.HttpMethod == "OPTIONS")
        {
            ctx.Response.StatusCode = 204;
            ctx.Response.Close();
            return;
        }

        string body;
        using (var sr = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding))
            body = await sr.ReadToEndAsync(ct);

        try
        {
            var req      = JsonNode.Parse(body);
            var id       = req?["id"];
            var method   = req?["method"]?.GetValue<string>() ?? "";
            var params_  = req?["params"];

            object result = method switch
            {
                "initialize"   => (object)new
                {
                    protocolVersion = "2024-11-05",
                    capabilities    = new { tools = new { listChanged = false } },
                    serverInfo      = new { name = "vvvv-mcp-bridge", version = BridgeVersion.Current },
                    instructions    = BridgeInstructions.Text
                },
                "tools/list"   => new { tools = ToolSchemas.LiveEditorTools },
                "tools/call"   => HandleToolCall(params_),
                "ping"         => new { },
                _              => (object)new { error = new { code = -32601, message = $"Method not found: {method}" } }
            };

            var json  = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result }, JsonOpts);
            var bytes = Encoding.UTF8.GetBytes(json);
            ctx.Response.ContentType     = "application/json";
            ctx.Response.ContentLength64 = bytes.Length;
            ctx.Response.StatusCode      = 200;
            await ctx.Response.OutputStream.WriteAsync(bytes, ct);
        }
        catch (Exception ex)
        {
            var err   = JsonSerializer.Serialize(new { jsonrpc = "2.0", error = new { code = -32603, message = ex.Message } }, JsonOpts);
            var bytes = Encoding.UTF8.GetBytes(err);
            ctx.Response.ContentType     = "application/json";
            ctx.Response.ContentLength64 = bytes.Length;
            ctx.Response.StatusCode      = 200;
            await ctx.Response.OutputStream.WriteAsync(bytes, ct);
        }
        finally
        {
            ctx.Response.Close();
        }
    }

    public async Task HandleSseAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        var sessionId = Guid.NewGuid().ToString("N");
        ctx.Response.ContentType = "text/event-stream";
        ctx.Response.Headers.Add("Cache-Control", "no-cache");
        ctx.Response.Headers.Add("Access-Control-Allow-Origin", "*");
        ctx.Response.Headers.Add("Connection", "keep-alive");
        ctx.Response.StatusCode = 200;

        var session = new SseSession(ctx.Response.OutputStream);
        _sessions[sessionId] = session;

        try
        {
            await session.SendAsync("endpoint", $"/mcp/message?sessionId={sessionId}", ct);
            while (!ct.IsCancellationRequested && !session.Closed)
            {
                await Task.Delay(15_000, ct);
                await session.SendAsync("ping", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(), ct);
            }
        }
        catch (OperationCanceledException) { }
        catch { }
        finally
        {
            _sessions.TryRemove(sessionId, out _);
            session.Close();
        }
    }

    public async Task HandleMessageAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        var sessionId = ctx.Request.QueryString["sessionId"] ?? "";
        _sessions.TryGetValue(sessionId, out var session);

        string body;
        using (var sr = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding))
            body = await sr.ReadToEndAsync(ct);

        // ACK immediately per MCP spec
        ctx.Response.StatusCode = 202;
        ctx.Response.ContentLength64 = 0;
        ctx.Response.Close();

        if (session is null) return;

        try
        {
            var req    = JsonNode.Parse(body);
            var id     = req?["id"];
            var method = req?["method"]?.GetValue<string>() ?? "";
            var params_ = req?["params"];

            object result = method switch
            {
                "initialize"   => new
                {
                    protocolVersion = "2024-11-05",
                    capabilities    = new { tools = new { listChanged = false } },
                    serverInfo      = new { name = "vvvv-mcp-bridge", version = BridgeVersion.Current },
                    instructions    = BridgeInstructions.Text
                },
                "tools/list"   => new { tools = ToolSchemas.LiveEditorTools },
                "tools/call"   => HandleToolCall(params_),
                "ping"         => (object)new { },
                _              => new { error = new { code = -32601, message = $"Method not found: {method}" } }
            };

            var response = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result }, JsonOpts);
            await session.SendAsync("message", response, ct);
        }
        catch (Exception ex)
        {
            var err = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                error   = new { code = -32603, message = ex.Message }
            }, JsonOpts);
            await session.SendAsync("message", err, ct);
        }
    }

    private object HandleToolCall(JsonNode? params_)
    {
        var name   = params_?["name"]?.GetValue<string>() ?? "";
        var args   = params_?["arguments"]?.ToJsonString() ?? "{}";
        var result = _dispatch(name, args);
        return new { content = new[] { new { type = "text", text = result } } };
    }

    // ── SSE session ───────────────────────────────────────────────────────────

    private sealed class SseSession
    {
        private readonly Stream _stream;
        private readonly SemaphoreSlim _lock = new(1, 1);
        public bool Closed { get; private set; }

        public SseSession(Stream stream) => _stream = stream;

        public async Task SendAsync(string eventType, string data, CancellationToken ct)
        {
            if (Closed) return;
            await _lock.WaitAsync(ct);
            try
            {
                var bytes = Encoding.UTF8.GetBytes($"event: {eventType}\ndata: {data}\n\n");
                await _stream.WriteAsync(bytes, ct);
                await _stream.FlushAsync(ct);
            }
            catch { Closed = true; }
            finally { _lock.Release(); }
        }

        public void Close() { Closed = true; try { _stream.Close(); } catch { } }
    }
}

/// <summary>MCP tool schemas for the live-editor tools served by the bridge.</summary>
internal static class ToolSchemas
{
    private static object Tool(string name, string description, object properties, string[] required)
        => new { name, description, inputSchema = new { type = "object", properties, required } };

    private static object Prop(string type, string description, string? def = null)
        => def is null ? new { type, description } : (object)new { type, description, @default = def };

    public static readonly object[] LiveEditorTools =
    [
        // ── Bridge / editor state ──────────────────────────────────────────────
        Tool("check_bridge_connection",  "Check if vvvv bridge is running and return runtime state.", new { }, []),
        Tool("get_running_documents",    "List all .vl documents open in vvvv.", new { }, []),
        Tool("get_vvvv_errors",          "Get current compilation errors from vvvv.", new { }, []),
        Tool("get_vvvv_state",           "Get vvvv runtime state (running, paused, frame count).", new { }, []),
        Tool("get_vvvv_log",
            "Get recent log entries from the vvvv console.",
            new { limit    = Prop("integer", "Max entries to return", "50"),
                  severity = Prop("string",  "Minimum severity: info | warning | error") }, []),
        Tool("get_open_tabs", "Get list of open tabs/patches in the vvvv editor.", new { }, []),
        Tool("open_document_in_vvvv",
            "Open a .vl document in the running vvvv instance.",
            new { filePath = Prop("string", "Absolute path to the .vl file") }, ["filePath"]),
        Tool("close_document_in_vvvv",
            "Close a document in the running vvvv instance.",
            new { filePath = Prop("string", "Absolute path to the .vl file"),
                  save     = Prop("boolean", "Save before closing", "false") }, ["filePath"]),
        Tool("save_document_in_vvvv",
            "Save a document in vvvv to disk. Pass 'all' to save all open documents.",
            new { filePath = Prop("string", "Absolute path or 'all'") }, ["filePath"]),
        Tool("reload_file_in_vvvv",
            "Force vvvv to reload a .vl file from disk after external edits.",
            new { filePath = Prop("string", "Absolute path to the .vl file") }, ["filePath"]),
        Tool("undo_in_vvvv",  "Undo the last action on the active canvas.", new { }, []),
        Tool("redo_in_vvvv",  "Redo the last undone action on the active canvas.", new { }, []),
        Tool("set_value_live",
            "Set a pin's default value on the LIVE running patch via the vvvv editor API — " +
            "undo-integrated (Ctrl+Z works) and no file reload flash. The document must be open in vvvv. " +
            "Target the NODE's elementId (from read_patch) and address the pin by NAME.",
            new { elementId  = Prop("string", "The NODE's element id (from read_patch — the node, NOT the pin)"),
                  pinName    = Prop("string", "Pin name (e.g. 'Period', 'Filter Time')"),
                  value      = Prop("string", "Value to set — parsed to the pin's type (e.g. '0.5', 'true', 'hello')"),
                  filePath   = Prop("string", "Optional: .vl file path to resolve the document id"),
                  documentId = Prop("string", "Optional: document id (from read_patch); required if filePath not given"),
                  typeHint   = Prop("string", "Optional type hint: float | double | int | bool | string") },
            ["elementId", "pinName", "value"]),

        // ── Build patch (primary write path) ──────────────────────────────────
        Tool("build_patch",
            "Build a whole connected subgraph in ONE call: resolves nodes against the live vvvv registry " +
            "(exact pins+types), adds NuGet deps, declares pins, auto-layouts, wires links, saves, reloads, " +
            "and reports compile errors. Pre-validates and AUTO-FIXES correctable issues (inserts missing " +
            "RootScene, catches radians/cycles errors). THE primary way to create patch content.",
            new { spec = Prop("string",
                "JSON build spec: { filePath, nodes:[{key,name,category?,package?,kind?,bounds?,values?}], " +
                "pads:[{key,type,value?,bounds?}], links:[{from,to}], verify?, open?, verbosity?, autoFix? }") },
            ["spec"]),

        // ── Live node catalog ─────────────────────────────────────────────────
        Tool("search_nodes_live",
            "Search the LIVE node registry of this vvvv instance — exact pins, real types, only nodes " +
            "actually placeable now. Set includePins=true to get pin details in one call.",
            new { query       = Prop("string", "Node name, category, or keyword"),
                  category    = Prop("string", "Optional category prefix filter (e.g. 'Stride.Models')"),
                  limit       = Prop("integer", "Max results (default 20)", "20"),
                  includePins = Prop("boolean", "Include full pin lists with types", "false"),
                  visibility  = Prop("string", "default | advanced | all") }, ["query"]),
        Tool("get_node_details_live",
            "Get exact pin names, real pin types and defaults for a node from the LIVE vvvv registry. " +
            "Searches all visibility tiers. For multiple nodes use batch_lookup_nodes_live.",
            new { name         = Prop("string", "Exact node name (e.g. 'Box', 'LFO', 'TransformSRT')"),
                  category     = Prop("string", "Optional category hint to disambiguate"),
                  includeHidden = Prop("boolean", "Search all visibility levels (default true)", "true") }, ["name"]),
        Tool("batch_lookup_nodes_live",
            "Look up multiple nodes by exact name in one call — more efficient than repeated get_node_details_live. " +
            "Returns full pin details for each node.",
            new { nodesJson = Prop("string",
                "JSON array of names or {name,category?} objects. Example: '[\"LFO\",{\"name\":\"Box\",\"category\":\"Stride.Models\"}]'") },
            ["nodesJson"]),
        Tool("refresh_live_nodes",
            "Rebuild the live node snapshot inside vvvv (e.g. after installing a new NuGet pack).",
            new { }, []),

        // ── Offline node catalog ──────────────────────────────────────────────
        Tool("search_nodes",
            "Search the OFFLINE vvvv node catalog by name, category, or keyword. " +
            "No pins returned — call get_node_details for pins. Prefer search_nodes_live when bridge is up.",
            new { query    = Prop("string", "Node name, category, or keyword"),
                  category = Prop("string", "Optional category prefix filter"),
                  limit    = Prop("integer", "Max results (default 25)", "25") }, ["query"]),
        Tool("get_node_details",
            "Get full details of a vvvv node from the offline catalog by name. " +
            "Tolerant: accepts exact names, full names, and variant forms like 'Rotation (Successive)'.",
            new { name = Prop("string", "Node name (e.g. 'TransformSRT', 'Box', 'LFO')") }, ["name"]),
        Tool("list_categories",
            "List all node categories in the vvvv node catalog. Optionally filter by prefix.",
            new { prefix = Prop("string", "Optional category prefix (e.g. '3D', 'Stride', 'Math')") }, []),
        Tool("list_packages",
            "List all available vvvv packages/libraries in the node catalog.",
            new { }, []),

        // ── Patch read ────────────────────────────────────────────────────────
        Tool("read_patch",
            "Parse a vvvv gamma .vl patch file and return its complete structure: nodes, pins, links, pads, dependencies.",
            new { filePath = Prop("string", "Absolute path to the .vl file") }, ["filePath"]),
        Tool("explain_patch",
            "Get a human-readable natural language explanation of a vvvv gamma .vl patch file.",
            new { filePath = Prop("string", "Absolute path to the .vl file") }, ["filePath"]),
        Tool("list_patch_dependencies",
            "List all NuGet package dependencies of a vvvv gamma .vl patch file.",
            new { filePath = Prop("string", "Absolute path to the .vl file") }, ["filePath"]),

        // ── Patch write ───────────────────────────────────────────────────────
        Tool("create_patch",
            "Create a new empty vvvv gamma .vl patch file with standard Application process structure. " +
            "mode 'file' (default) writes from scratch; mode 'editor' also opens it in vvvv.",
            new { filePath     = Prop("string", "Absolute file path for the new .vl file"),
                  category     = Prop("string", "Main category name (default 'Main')", "Main"),
                  dependencies = Prop("string", "Comma-separated NuGet dependencies (default 'VL.CoreLib')", "VL.CoreLib"),
                  mode         = Prop("string", "'file' (default) or 'editor'", "file") }, ["filePath"]),
        Tool("add_node",
            "Add a single node to a vvvv gamma .vl patch. Pins are auto-declared from the live registry. " +
            "For more than one node, prefer build_patch.",
            new { filePath   = Prop("string", "Absolute path to the .vl file"),
                  nodeName   = Prop("string", "Node name (e.g. '+', 'Box', 'LFO')"),
                  category   = Prop("string", "Full category name — optional when name is unambiguous"),
                  dependency = Prop("string", "Dependency .vl file — normally auto-detected"),
                  nodeKind   = Prop("string", "'OperationCallFlag' or 'ProcessAppFlag' — auto-detected"),
                  pins       = Prop("string", "Comma-separated 'Name:Kind' pin definitions — omit to auto-declare"),
                  bounds     = Prop("string", "Optional position as 'x,y,width,height'"),
                  verify     = Prop("boolean", "Reload in vvvv and report compile errors (default true)", "true") }, ["filePath", "nodeName"]),
        Tool("add_pad",
            "Add a value pad (IOBox) to a vvvv gamma .vl patch. Returns the pad ID for wiring.",
            new { filePath  = Prop("string", "Absolute path to the .vl file"),
                  typeName  = Prop("string", "Type name (e.g. 'Float32', 'Integer32', 'String', 'Boolean')"),
                  value     = Prop("string", "Optional initial value"),
                  bounds    = Prop("string", "Optional position as 'x,y,width,height'") }, ["filePath", "typeName"]),
        Tool("connect_pins",
            "Connect an output pin (or pad) to an input pin in a vvvv .vl patch.",
            new { filePath = Prop("string", "Absolute path to the .vl file"),
                  sourceId = Prop("string", "Source ID: output pin ID or pad ID"),
                  targetId = Prop("string", "Target ID: input pin ID") }, ["filePath", "sourceId", "targetId"]),
        Tool("remove_node",
            "Remove a node from a vvvv .vl patch. Also removes all connected links.",
            new { filePath = Prop("string", "Absolute path to the .vl file"),
                  nodeId   = Prop("string", "ID of the node to remove") }, ["filePath", "nodeId"]),
        Tool("remove_link",
            "Remove a connection from a vvvv .vl patch.",
            new { filePath = Prop("string", "Absolute path to the .vl file"),
                  linkId   = Prop("string", "ID of the link to remove") }, ["filePath", "linkId"]),
        Tool("set_value",
            "Set the value of a pad or pin default in a vvvv .vl patch (static XML edit, no live update).",
            new { filePath     = Prop("string", "Absolute path to the .vl file"),
                  elementId    = Prop("string", "ID of the pad or pin"),
                  value        = Prop("string", "The value to set"),
                  elementType  = Prop("string", "'pad' (default) or 'pin'", "pad") }, ["filePath", "elementId", "value"]),

        // ── Knowledge ─────────────────────────────────────────────────────────
        Tool("list_knowledge",
            "List all available vvvv knowledge documents (names and descriptions).",
            new { }, []),
        Tool("read_knowledge",
            "Read the full content of a vvvv knowledge document by name. Use list_knowledge first.",
            new { name = Prop("string", "Document name (e.g. 'vl-quickref', 'vl-common-graphs')") }, ["name"]),
        Tool("search_knowledge",
            "Search across all vvvv knowledge documents for a specific topic. Returns relevant snippets.",
            new { query = Prop("string", "Search query (e.g. 'Stride RootScene', 'ForEach spread', 'LFO')"),
                  limit = Prop("integer", "Maximum results (default 3)", "3") }, ["query"]),

        // ── Templates ────────────────────────────────────────────────────────
        Tool("list_templates",
            "List all available vvvv template files (VL patches, C# nodes, SDSL shaders) by category.",
            new { category = Prop("string", "Optional filter: 'vl', 'csharp', or 'sdsl'") }, []),
        Tool("get_template",
            "Get the full content of a vvvv template file. Use list_templates first to see available paths.",
            new { path = Prop("string", "Relative path from list_templates, e.g. 'sdsl/shaders/TextureFX-Filter_TextureFX.sdsl'") }, ["path"]),

        // ── Generators ───────────────────────────────────────────────────────
        Tool("create_csharp_plugin",
            "Generate a C# custom node plugin for vvvv gamma. Creates a .cs and .csproj file.",
            new { name            = Prop("string", "Name of the node (e.g. 'MyFilter')"),
                  namespaceName   = Prop("string", "C# namespace (e.g. 'MyNodes')"),
                  outputDirectory = Prop("string", "Output directory path"),
                  pluginType      = Prop("string", "'operation' (default) or 'process'", "operation"),
                  inputs          = Prop("string", "Inputs as 'Name:Type' comma-separated (e.g. 'value:float,enabled:bool')"),
                  outputs         = Prop("string", "Outputs as 'Name:Type' comma-separated (e.g. 'result:float')"),
                  summary         = Prop("string", "Optional description"),
                  stateFields     = Prop("string", "For process: state fields as 'Name:Type' comma-separated") },
            ["name", "namespaceName", "outputDirectory"]),
        Tool("create_shader",
            "Generate a Stride SDSL shader file for vvvv gamma. " +
            "shaderType: texturefx (filter/mixer/source), compute, draw, shaderfx.",
            new { name            = Prop("string", "Shader name (e.g. 'Blur', 'ColorGrade')"),
                  outputDirectory = Prop("string", "Output directory (shader goes in 'shaders' subdirectory)"),
                  shaderType      = Prop("string", "Type: 'texturefx' (default), 'compute', 'draw', 'shaderfx'", "texturefx"),
                  variant         = Prop("string", "For texturefx: 'filter' (default), 'mixer', or 'source'", "filter"),
                  description     = Prop("string", "Optional description") },
            ["name", "outputDirectory"]),

        // ── Practical knowledge ───────────────────────────────────────────────
        Tool("search_practical",
            "Search the practical vvvv knowledge index: help patch examples, forum solutions, " +
            "dev-team answers, and code snippets. Uses SQLite FTS5 BM25 ranking.",
            new { query  = Prop("string", "Search query (e.g. 'ForEach spread', 'TextureFX filter', 'IObservable')"),
                  source = Prop("string", "Optional filter: 'help-patch' | 'forum-solution' | 'forum-dev' | 'forum-snippet'"),
                  limit  = Prop("integer", "Max results (default 10)", "10") }, ["query"]),
        Tool("get_index_stats",
            "Returns the current size of the SQLite search index (knowledge, nodes, practical counts).",
            new { }, []),

        // ── File tools ────────────────────────────────────────────────────────
        Tool("read_file",
            "Read the contents of a source file. Supports .vl, .cs, .csproj, .sdsl, .hlsl, .json, .xml, .md and other text files.",
            new { filePath  = Prop("string", "Absolute path to the file to read"),
                  startLine = Prop("integer", "Optional: start line (1-indexed). Omit to read from beginning."),
                  endLine   = Prop("integer", "Optional: end line (1-indexed, inclusive). Omit to read to end.") }, ["filePath"]),
        Tool("list_directory",
            "List files and subdirectories in a directory. Useful for exploring vvvv project structure.",
            new { directoryPath  = Prop("string", "Absolute path to the directory"),
                  extensionFilter = Prop("string", "Optional file extension filter (e.g. '.vl', '.cs', '.sdsl')") }, ["directoryPath"]),
    ];
}
