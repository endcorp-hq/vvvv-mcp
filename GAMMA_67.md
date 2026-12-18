# VL.MCP.HDE for vvvv gamma 6.7

This is an unofficial Windows preview based on [VL.MCP.HDE 0.3.5](https://github.com/digitalwannabe/vvvv-mcp/tree/5ad176f0d15f53ff49c4716ee0a10a929dfac471). It targets VL 2024.6.7. The author requires a paid licence for business or client use. See [LICENSE.md](LICENSE.md) and [third-party notices](THIRD-PARTY-NOTICES.md). Gamma has its own licensing terms.

## Try the bridge

1. Extract the whole zip to a new folder. Keep the lib folder beside the extension. Use a separate gamma 6.7 session without another MCP extension or a live project open.
2. Open **VL.MCP.HDE.vl** in gamma 6.7. Open **Gamma67_Test.vl** in that same instance. This is a disposable blank document. You can leave your NuGet packages alone.
3. Open [ping](http://127.0.0.1:7123/api/ping) on that PC. Look for `0.3.5-gamma67.1`. Check that [documents](http://127.0.0.1:7123/api/documents) lists Gamma67_Test.vl and [node statistics](http://127.0.0.1:7123/api/nodes/stats) shows a positive node count after the editor finishes loading. A ping alone only confirms the listener started.
4. Add a Streamable HTTP server to your MCP client at `http://127.0.0.1:7123/mcp`. Ask it to list open documents and look up LFO. For a write check, ask it to add a Float32 pad with value 3.5 to Gamma67_Test.vl using build_patch. Verify the value on the canvas and check [compile errors](http://127.0.0.1:7123/api/errors). Stop if you see missing nodes, an empty registry or a stale canvas.
5. To remove the preview, exit that gamma session and remove the extracted folder. No global tool or NuGet installation is needed.

The bridge listens on this PC only. It has no login. Local programs can read files and change patches while it runs. Use a trusted machine and approve tool calls individually. Keep a copy of any project you edit.

## Optional chat

Alt+C opens Open WebUI in the default browser. This replaces the embedded panel, which needs newer window and browser nodes. It needs [uv](https://docs.astral.sh/uv/) on PATH and a configured model. First launch downloads Open WebUI. The local chat service uses port 7125 without a login. It stores data separately in `%LOCALAPPDATA%\vvvv-mcp\gamma67-openwebui-data`. If the tools are missing, add the MCP URL above in Open WebUI. Closing the browser leaves chat running until the extension stops. Remove the chat data separately if you no longer need it.

## Verification and source

The .NET 8 build and local transport tests ran on macOS. They covered MCP initialization, 19 advertised tools, a patch write and read, rejection of a foreign browser origin and release of the port. The six-link offline test used Box pins from the repository sample. Windows editor loading, live node lookup, editing, reload and browser chat still need an on-machine test.

NuGet flagged [SQLite](https://github.com/advisories/GHSA-2m69-gcr7-jv3q) and [System.Text.Json](https://github.com/advisories/GHSA-8g4q-xg66-9fp4) in the build dependency graph. The preview includes neither library. The bridge works without SQLite and uses the host's .NET 8 JSON runtime. Keep that runtime patched.

To build from the release tag, use Git and the .NET 8 SDK. The preview was built with SDK 8.0.428. The ZIP also includes a source diff against the upstream 0.3.5 tag.

```powershell
git clone --branch gamma67-0.3.5-preview.1 https://github.com/endcorp-hq/vvvv-mcp.git source
cd source
dotnet build src/VvvvMcp.Tests -c Release --source https://api.nuget.org/v3/index.json -warnaserror -p:DebugType=None
dotnet run --no-build --project src/VvvvMcp.Tests -c Release -- --bridge-only
```

The two DLLs are in VL.MCP.HDE/lib/net8.0. The blank patch comes from knowledge/templates/vl/empty_new_patch.vl.
