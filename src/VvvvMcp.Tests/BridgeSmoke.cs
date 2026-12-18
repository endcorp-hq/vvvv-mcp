using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using VL.MCP;

internal static class BridgeSmoke
{
    public static async Task RunAsync()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        Environment.SetEnvironmentVariable("VVVV_MCP_BRIDGE_PORT", port.ToString());
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
            Timeout = TimeSpan.FromSeconds(15) };
        using var bridge = new MCPBridgeServer();
        // No HDE on this host. Exercise the real transport, not the live editor APIs.
        if (!bridge.Update(null!, port)) throw new Exception("Listener failed");
        var ping = await client.GetFromJsonAsync<JsonObject>("api/ping");
        if (ping?["version"]?.ToString() != "0.3.5-gamma67.1") throw new Exception("Wrong bridge");
        var init = await Request(client, "initialize", new { protocolVersion = "2025-03-26" });
        if (init["protocolVersion"]?.ToString() != "2025-03-26") throw new Exception("Handshake");
        using var ack = await client.PostAsJsonAsync("mcp", new { jsonrpc = "2.0", method = "notifications/initialized" });
        if (ack.StatusCode != HttpStatusCode.Accepted) throw new Exception("Notification");
        var tools = (await Request(client, "tools/list", new { }))["tools"]!.AsArray();
        if (!tools.Any(t => t?["name"]?.ToString() == "build_patch")) throw new Exception("No builder");
        await RoundTrip(client);
        client.DefaultRequestHeaders.Add("Origin", "https://example.invalid");
        using var blocked = await client.GetAsync("api/ping");
        if (blocked.StatusCode != HttpStatusCode.Forbidden) throw new Exception("Unexpected browser access");
        bridge.Dispose();
        using var next = new MCPBridgeServer();
        if (!next.Update(null!, port)) throw new Exception("Listener not released");
        Console.WriteLine($"HTTP bridge passed: handshake, {tools.Count} tools, write/read, origin, restart");
    }

    static async Task<JsonNode> Request(HttpClient client, string method, object args)
    {
        using var response = await client.PostAsJsonAsync("mcp", new { jsonrpc = "2.0", id = 1, method, @params = args });
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadFromJsonAsync<JsonNode>();
        return json?["result"] ?? throw new Exception(json?.ToString());
    }

    static async Task RoundTrip(HttpClient client)
    {
        string filePath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.vl");
        try
        {
            var spec = JsonSerializer.Serialize(new { filePath, verify = false,
                pads = new[] { new { key = "test", type = "Float32", value = "3.5" } } });
            var result = await Request(client, "tools/call", new { name = "build_patch", arguments = new { spec } });
            if (!File.Exists(filePath)) throw new Exception(result.ToString());
            var root = XDocument.Load(filePath).Root!;
            if ((string?)root.Attribute("LanguageVersion") != "2024.6.7" ||
                (string?)root.Element("NugetDependency")?.Attribute("Version") != "2024.6.7")
                throw new Exception("Wrong document version");
            var read = await Request(client, "tools/call", new { name = "read_patch", arguments = new { filePath } });
            var data = JsonNode.Parse(read["content"]![0]!["text"]!.ToString())!;
            if (data["pads"]?[0]?["value"]?.ToString() != "3.5") throw new Exception(read.ToString());
        }
        finally { File.Delete(filePath); }
    }
}
