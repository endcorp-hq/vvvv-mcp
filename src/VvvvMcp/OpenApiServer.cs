using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace VvvvMcp;

/// <summary>
/// HTTP server that exposes all MCP tools as OpenAPI-compatible REST endpoints.
/// Intended for use with hosted Open WebUI instances that support OpenAPI tool servers
/// but not Streamable HTTP MCP connections.
///
/// Endpoints:
///   GET  /openapi.json        → OpenAPI 3.1 spec (base URL inferred from Host header)
///   GET  /tools               → list of tool names + descriptions
///   POST /tools/{name}        → invoke a tool (JSON body = named arguments)
///   GET  /health              → bridge + server status
/// </summary>
public sealed class OpenApiServer : IDisposable
{
    private readonly IServiceProvider _services;
    private readonly IReadOnlyList<ToolInfo> _tools;
    private readonly Dictionary<string, ToolInfo> _toolMap;
    private readonly ILogger<OpenApiServer> _logger;
    private readonly int _port;

    private HttpListener? _listener;
    private CancellationTokenSource? _cts;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public OpenApiServer(
        IServiceProvider services,
        IReadOnlyList<ToolInfo> tools,
        int port,
        ILogger<OpenApiServer> logger)
    {
        _services = services;
        _tools    = tools;
        _toolMap  = tools.ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);
        _logger   = logger;
        _port     = port;
    }

    /// <summary>
    /// Start the HTTP listener. Tries to bind on all interfaces first (needed for Docker
    /// access via host.docker.internal); falls back to localhost-only if that fails.
    /// Returns true if the server started successfully.
    /// </summary>
    public bool Start()
    {
        _cts = new CancellationTokenSource();

        // http://+:PORT/ binds all interfaces (needs admin or netsh registration on Windows).
        // http://localhost:PORT/ is always available but Docker containers cannot reach it
        // via host.docker.internal.
        var prefixes = new[]
        {
            ($"http://+:{_port}/",         true),   // all interfaces
            ($"http://localhost:{_port}/", false),   // localhost fallback
        };

        foreach (var (prefix, allInterfaces) in prefixes)
        {
            try
            {
                _listener = new HttpListener();
                _listener.Prefixes.Add(prefix);
                _listener.Start();

                if (allInterfaces)
                {
                    _logger.LogInformation(
                        "OpenAPI tool server listening on all interfaces — " +
                        "local: http://localhost:{Port}/openapi.json  " +
                        "Docker: http://host.docker.internal:{Port}/openapi.json",
                        _port, _port);
                }
                else
                {
                    _logger.LogWarning(
                        "OpenAPI tool server listening on localhost only (http://localhost:{Port}/openapi.json). " +
                        "Docker containers may not reach this. To allow all interfaces, run as administrator " +
                        "or register the URL reservation: " +
                        "netsh http add urlacl url=\"http://+:{Port}/\" user=\"NT AUTHORITY\\Everyone\"",
                        _port, _port);
                }

                _logger.LogInformation("Serving {Count} tools. Press Ctrl+C to stop.", _tools.Count);
                _ = Task.Run(() => RequestLoop(_cts.Token));
                return true;
            }
            catch (HttpListenerException ex)
            {
                _listener?.Close();
                _listener = null;
                _logger.LogDebug("Could not bind to {Prefix}: {Error}", prefix, ex.Message);
            }
        }

        _logger.LogError("OpenAPI server failed to start — all bind attempts failed");
        return false;
    }

    // ── Request loop ──────────────────────────────────────────────────────────

    private async Task RequestLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener?.IsListening == true)
        {
            try
            {
                var ctx = await _listener.GetContextAsync().WaitAsync(ct);
                _ = Task.Run(() => HandleRequest(ctx, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (HttpListenerException)      { break; }
            catch { /* swallow — keep loop alive */ }
        }
    }

    private async Task HandleRequest(HttpListenerContext ctx, CancellationToken ct)
    {
        var req = ctx.Request;
        var res = ctx.Response;

        // Permissive CORS — OWUI and browser clients need cross-origin access
        res.AddHeader("Access-Control-Allow-Origin",  "*");
        res.AddHeader("Access-Control-Allow-Methods", "GET, POST, OPTIONS");
        res.AddHeader("Access-Control-Allow-Headers", "Content-Type, Authorization, Accept");

        try
        {
            if (req.HttpMethod == "OPTIONS")
            {
                res.StatusCode = 204;
                res.Close();
                return;
            }

            var path   = req.Url?.AbsolutePath ?? "/";
            var method = req.HttpMethod;

            switch ((method, path))
            {
                case ("GET", "/"):
                    // Redirect root to spec
                    res.StatusCode         = 302;
                    res.RedirectLocation   = "/openapi.json";
                    res.Close();
                    return;

                case ("GET", "/openapi.json"):
                    await HandleGetSpec(ctx);
                    return;

                case ("GET", "/tools"):
                    HandleGetToolsList(res);
                    return;

                case ("GET", "/health"):
                    HandleHealth(res);
                    return;
            }

            if (method == "POST" && path.StartsWith("/tools/", StringComparison.Ordinal))
            {
                var toolName = path["/tools/".Length..].Trim('/');
                await HandleToolCall(ctx, toolName, ct);
                return;
            }

            res.StatusCode = 404;
            WriteJson(res, new { error = "Not found", path });
        }
        catch (Exception ex)
        {
            try
            {
                res.StatusCode = 500;
                WriteJson(res, new { error = ex.Message });
            }
            catch { /* response may already be partially written */ }
        }
        finally
        {
            try { res.Close(); } catch { }
        }
    }

    // ── Spec ──────────────────────────────────────────────────────────────────

    private Task HandleGetSpec(HttpListenerContext ctx)
    {
        // Use the Host header so Docker clients get the right base URL in the spec.
        // When OWUI fetches from http://host.docker.internal:7124/openapi.json the Host
        // header is "host.docker.internal:7124" — the spec server URL mirrors that.
        var host   = ctx.Request.Headers["Host"] ?? $"localhost:{_port}";
        var scheme = ctx.Request.IsSecureConnection ? "https" : "http";
        var spec   = BuildSpec($"{scheme}://{host}");
        WriteRaw(ctx.Response, Encoding.UTF8.GetBytes(spec), "application/json; charset=utf-8");
        return Task.CompletedTask;
    }

    private string BuildSpec(string baseUrl)
    {
        var paths = new JsonObject();

        foreach (var tool in _tools)
        {
            var props       = new JsonObject();
            var requiredArr = new JsonArray();

            foreach (var param in tool.Parameters)
            {
                var prop = new JsonObject { ["type"] = param.SchemaType };

                if (!string.IsNullOrWhiteSpace(param.Description))
                    prop["description"] = param.Description;

                if (param.DefaultValue is not null)
                {
                    prop["default"] = param.SchemaType switch
                    {
                        "boolean" => bool.TryParse(param.DefaultValue, out var b)
                                     ? (JsonNode)JsonValue.Create(b) : JsonValue.Create(false),
                        "integer" => int.TryParse(param.DefaultValue, out var n)
                                     ? (JsonNode)JsonValue.Create(n) : JsonValue.Create(0),
                        "number"  => double.TryParse(param.DefaultValue, System.Globalization.NumberStyles.Any,
                                     System.Globalization.CultureInfo.InvariantCulture, out var d)
                                     ? (JsonNode)JsonValue.Create(d) : JsonValue.Create(0.0),
                        _         => JsonValue.Create(param.DefaultValue)
                    };
                }

                props[param.Name] = prop;

                if (param.Required)
                    requiredArr.Add(JsonValue.Create(param.Name));
            }

            var schema = new JsonObject { ["type"] = "object" };
            if (props.Count > 0)       schema["properties"] = props;
            if (requiredArr.Count > 0) schema["required"]   = requiredArr;

            // Truncate very long descriptions for the summary line
            var summary = tool.Description.Length > 240
                ? tool.Description[..240].TrimEnd() + " …"
                : tool.Description;

            var op = new JsonObject
            {
                ["operationId"] = tool.Name,
                ["summary"]     = summary,
                ["description"] = tool.Description,
                ["tags"]        = new JsonArray { JsonValue.Create(GetTag(tool.ToolType.Name)) },
                ["requestBody"] = new JsonObject
                {
                    // requestBody is optional when the tool has no required params
                    ["required"] = JsonValue.Create(requiredArr.Count > 0),
                    ["content"]  = new JsonObject
                    {
                        ["application/json"] = new JsonObject { ["schema"] = schema }
                    }
                },
                ["responses"] = new JsonObject
                {
                    ["200"] = new JsonObject
                    {
                        ["description"] = "Tool result as JSON",
                        ["content"] = new JsonObject
                        {
                            ["application/json"] = new JsonObject
                            {
                                // Result is either an object or a stringified JSON value
                                ["schema"] = new JsonObject { ["type"] = "object" }
                            }
                        }
                    },
                    ["500"] = new JsonObject
                    {
                        ["description"] = "Tool execution error",
                        ["content"] = new JsonObject
                        {
                            ["application/json"] = new JsonObject
                            {
                                ["schema"] = new JsonObject
                                {
                                    ["type"] = "object",
                                    ["properties"] = new JsonObject
                                    {
                                        ["error"] = new JsonObject { ["type"] = "string" },
                                        ["tool"]  = new JsonObject { ["type"] = "string" }
                                    }
                                }
                            }
                        }
                    }
                }
            };

            paths[$"/tools/{tool.Name}"] = new JsonObject { ["post"] = op };
        }

        var version = typeof(OpenApiServer).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

        var spec = new JsonObject
        {
            ["openapi"] = "3.1.0",
            ["info"] = new JsonObject
            {
                ["title"]       = "vvvv-mcp Tool Server",
                ["version"]     = version,
                // ServerInstructions.Text is the Tier-0 knowledge injected by the MCP server
                // in the `initialize` response. Including it here serves the same purpose for
                // OpenAPI-connected LLMs: the AI gets the full vvvv patching context upfront.
                ["description"] = ServerInstructions.Text
            },
            ["servers"] = new JsonArray
            {
                new JsonObject
                {
                    ["url"]         = baseUrl,
                    ["description"] = "vvvv-mcp tool server"
                }
            },
            ["paths"] = paths
        };

        return spec.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static string GetTag(string toolTypeName) =>
        // e.g. "BridgeTools" → "Bridge", "NodeCatalogTools" → "NodeCatalog"
        toolTypeName.EndsWith("Tools", StringComparison.Ordinal)
            ? toolTypeName[..^"Tools".Length]
            : toolTypeName;

    // ── Tools list ────────────────────────────────────────────────────────────

    private void HandleGetToolsList(HttpListenerResponse res)
    {
        var list = _tools.Select(t => new
        {
            name        = t.Name,
            summary     = t.Description.Length > 120 ? t.Description[..120] + " …" : t.Description,
            parameters  = t.Parameters.Count,
            required    = t.Parameters.Count(p => p.Required),
            tag         = GetTag(t.ToolType.Name)
        });

        WriteJson(res, new { count = _tools.Count, tools = list });
    }

    // ── Health ────────────────────────────────────────────────────────────────

    private void HandleHealth(HttpListenerResponse res) =>
        WriteJson(res, new
        {
            status    = "ok",
            server    = "vvvv-mcp-openapi",
            port      = _port,
            tools     = _tools.Count,
            uptime    = Environment.TickCount64 / 1000
        });

    // ── Tool invocation ───────────────────────────────────────────────────────

    private async Task HandleToolCall(HttpListenerContext ctx, string toolName, CancellationToken ct)
    {
        var req = ctx.Request;
        var res = ctx.Response;

        if (!_toolMap.TryGetValue(toolName, out var tool))
        {
            res.StatusCode = 404;
            WriteJson(res, new { error = $"Tool '{toolName}' not found" });
            return;
        }

        // Parse optional JSON body
        JsonNode? args = null;
        try
        {
            string body;
            using (var sr = new StreamReader(req.InputStream, req.ContentEncoding))
                body = await sr.ReadToEndAsync(ct);

            if (!string.IsNullOrWhiteSpace(body))
                args = JsonNode.Parse(body);
        }
        catch (Exception ex)
        {
            res.StatusCode = 400;
            WriteJson(res, new { error = $"Invalid request body: {ex.Message}" });
            return;
        }

        // Build the argument array for method.Invoke()
        var methodParams = tool.Method.GetParameters();
        var invokeArgs   = new object?[methodParams.Length];

        for (int i = 0; i < methodParams.Length; i++)
        {
            var p    = methodParams[i];
            var node = args?[p.Name!];

            if (node is null)
            {
                invokeArgs[i] = p.HasDefaultValue
                    ? p.DefaultValue
                    : GetTypeDefault(p.ParameterType);
                continue;
            }

            try   { invokeArgs[i] = CoerceNode(node, p.ParameterType); }
            catch (Exception ex)
            {
                res.StatusCode = 400;
                WriteJson(res, new { error = $"Invalid value for '{p.Name}': {ex.Message}" });
                return;
            }
        }

        // Instantiate the tool class — its constructor dependencies are singletons,
        // so ActivatorUtilities is cheap here (new thin wrapper, same service instances).
        object toolInstance;
        try
        {
            toolInstance = ActivatorUtilities.CreateInstance(_services, tool.ToolType);
        }
        catch (Exception ex)
        {
            res.StatusCode = 500;
            WriteJson(res, new { error = $"Failed to create tool instance: {ex.Message}", tool = toolName });
            return;
        }

        // Invoke and await the result
        object? result;
        try
        {
            var raw = tool.Method.Invoke(toolInstance, invokeArgs);

            if (raw is Task task)
            {
                await task;
                result = task.GetType().IsGenericType
                    ? task.GetType().GetProperty("Result")?.GetValue(task)
                    : null;
            }
            else
            {
                result = raw;
            }
        }
        catch (TargetInvocationException tie)
        {
            res.StatusCode = 500;
            WriteJson(res, new { error = tie.InnerException?.Message ?? tie.Message, tool = toolName });
            return;
        }
        catch (Exception ex)
        {
            res.StatusCode = 500;
            WriteJson(res, new { error = ex.Message, tool = toolName });
            return;
        }

        // Write the response.
        // Tools that return Task<string> already produce serialized JSON.
        // Tools that return Task<object> need serialization.
        if (result is string jsonString)
        {
            WriteRaw(res, Encoding.UTF8.GetBytes(jsonString), "application/json; charset=utf-8");
        }
        else if (result is not null)
        {
            WriteRaw(res,
                Encoding.UTF8.GetBytes(JsonSerializer.Serialize(result, JsonOpts)),
                "application/json; charset=utf-8");
        }
        else
        {
            WriteRaw(res, "null"u8.ToArray(), "application/json; charset=utf-8");
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static object? CoerceNode(JsonNode node, Type targetType)
    {
        var t = Nullable.GetUnderlyingType(targetType) ?? targetType;

        if (t == typeof(string))  return node.GetValue<string>();
        if (t == typeof(bool))    return node.GetValue<bool>();
        if (t == typeof(int))     return node.GetValue<int>();
        if (t == typeof(long))    return node.GetValue<long>();
        if (t == typeof(short))   return (short)node.GetValue<int>();
        if (t == typeof(float))   return (float)node.GetValue<double>();
        if (t == typeof(double))  return node.GetValue<double>();
        if (t == typeof(decimal)) return (decimal)node.GetValue<double>();

        // Any other type: try string coercion (e.g. object parameters that expect JSON strings)
        return node.ToString();
    }

    private static object? GetTypeDefault(Type type) =>
        type.IsValueType && Nullable.GetUnderlyingType(type) is null
            ? Activator.CreateInstance(type)
            : null;

    private void WriteJson(HttpListenerResponse res, object? obj)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(obj, JsonOpts));
        WriteRaw(res, bytes, "application/json; charset=utf-8");
    }

    private static void WriteRaw(HttpListenerResponse res, byte[] bytes, string contentType)
    {
        res.ContentType      = contentType;
        res.ContentLength64  = bytes.Length;
        res.OutputStream.Write(bytes);
    }

    public void Dispose()
    {
        _cts?.Cancel();
        try { _listener?.Stop(); } catch { }
        try { _listener?.Close(); } catch { }
    }
}
