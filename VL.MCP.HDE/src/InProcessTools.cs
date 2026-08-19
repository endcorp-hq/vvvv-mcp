using Microsoft.Extensions.Logging.Abstractions;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Xml.Linq;
using VvvvMcp.Core.Models;
using VvvvMcp.Core.Services;

namespace VL.MCP;

/// <summary>
/// Routes MCP tool calls from the in-vvvv SSE server (Open WebUI / bridge /mcp endpoint) to
/// the shared VvvvMcp.Core services — the SAME implementations the external stdio MCP server
/// uses. All 40 tools (except set_value_live) are available here.
///
/// Knowledge docs, templates, offline node catalog, and SQLite FTS5 search index are loaded
/// from the knowledge/ folder. Two search paths are tried in order:
///   1. Next to the assembly (lib/net8.0/knowledge/) — normal dotnet-built mode.
///   2. ../../knowledge/ relative to this source file — editable-packages mode where vvvv
///      hot-compiles the source via Roslyn; the assembly lands in a temp dir, not lib/net8.0/,
///      so MSBuild Content-copy items never run. The compile-time [CallerFilePath] is used
///      to navigate from VL.MCP.HDE/src/ → repo-root/knowledge/ reliably.
///
/// Live node resolution goes through a loopback BridgeClientService pointed at the bridge's
/// own /api/nodes endpoint — exactly one source of truth.
/// </summary>
internal sealed class InProcessTools
{
    private readonly PatchReaderService       _reader;
    private readonly PatchWriterService       _writer;
    private readonly NodeCatalogService       _catalog;
    private readonly PatchExplainerService    _explainer;
    private readonly BridgeClientService      _loopback;
    private readonly NodeResolutionService    _resolver;
    private readonly PatchBuilderService      _builder;
    private readonly KnowledgeService         _knowledge;
    private readonly TemplateService          _templates;
    private readonly SearchIndexService       _searchIndex;
    private readonly PluginGeneratorService   _pluginGen;
    private readonly ShaderGeneratorService   _shaderGen;

    public InProcessTools()
    {
        _loopback    = new BridgeClientService(NullLogger<BridgeClientService>.Instance);
        _catalog     = new NodeCatalogService(NullLogger<NodeCatalogService>.Instance);
        _knowledge   = new KnowledgeService(NullLogger<KnowledgeService>.Instance);
        _templates   = new TemplateService(NullLogger<TemplateService>.Instance);
        _searchIndex = new SearchIndexService(NullLogger<SearchIndexService>.Instance);
        _reader      = new PatchReaderService(NullLogger<PatchReaderService>.Instance);
        _writer      = new PatchWriterService(NullLogger<PatchWriterService>.Instance, _templates);
        _explainer   = new PatchExplainerService(NullLogger<PatchExplainerService>.Instance, _catalog);
        _resolver    = new NodeResolutionService(_loopback, _catalog, NullLogger<NodeResolutionService>.Instance);
        _builder     = new PatchBuilderService(_writer, _resolver, _loopback, NullLogger<PatchBuilderService>.Instance);
        _pluginGen   = new PluginGeneratorService(NullLogger<PluginGeneratorService>.Instance, _templates);
        _shaderGen   = new ShaderGeneratorService(NullLogger<ShaderGeneratorService>.Instance, _templates);
        _ = Task.Run(InitResourcesAsync);
    }

    public void SetBridgePort(int port) => _loopback.SetPort(port);

    private async Task InitResourcesAsync()
    {
        try
        {
            var knowledgePath = ResolveKnowledgePath();
            if (knowledgePath is null)
            {
                Console.Error.WriteLine("[vvvv-mcp] InProcessTools: knowledge/ directory not found (tried assembly dir and source dir).");
                return;
            }

            await _knowledge.LoadAsync(knowledgePath);
            await _templates.LoadAsync(knowledgePath);

            // Catalog: try next to assembly first (built), then VVVVNodeAnalyzer/output/ (source)
            var catalogPath = ResolveCatalogPath();
            if (catalogPath is not null)
                await _catalog.LoadAsync(catalogPath);

            // Use a distinct DB name so it doesn't clash with the stdio server's vvvv-search.db
            var dbPath = Path.Combine(knowledgePath, "vvvv-bridge-search.db");
            await _searchIndex.InitializeAsync(dbPath);

            if (_knowledge.IsLoaded)
            {
                await _searchIndex.RebuildKnowledgeIndexAsync(_knowledge.GetAllFiles());
                _knowledge.SetSearchIndex(_searchIndex);
            }
            if (_catalog.IsLoaded)
                await _searchIndex.RebuildNodeIndexAsync(_catalog.GetAllNodes());
            await _searchIndex.RebuildPracticalIndexAsync(knowledgePath);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[vvvv-mcp] InProcessTools resource init failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Resolves the knowledge directory using two strategies:
    /// 1. Next to the assembly (lib/net8.0/knowledge/) — dotnet-built mode.
    /// 2. ../../knowledge/ from this source file — vvvv editable-packages mode.
    ///    [CallerFilePath] embeds the path at compile time so it works regardless
    ///    of where the assembly is loaded from.
    /// </summary>
    private static string? ResolveKnowledgePath([CallerFilePath] string? sourceFile = null)
    {
        // Strategy 1: assembly-relative (dotnet build → lib/net8.0/knowledge/)
        var assemblyDir = Path.GetDirectoryName(typeof(InProcessTools).Assembly.Location);
        if (assemblyDir is not null)
        {
            var candidate = Path.Combine(assemblyDir, "knowledge");
            if (Directory.Exists(candidate))
                return candidate;
        }

        // Strategy 2: package-relative (vvvv editable-packages hot-compile)
        // This file lives at VL.MCP.HDE/src/InProcessTools.cs.
        // dotnet build copies knowledge/ one level up to VL.MCP.HDE/knowledge/.
        if (sourceFile is not null)
        {
            var srcDir = Path.GetDirectoryName(sourceFile);
            if (srcDir is not null)
            {
                var candidate = Path.GetFullPath(Path.Combine(srcDir, "..", "knowledge"));
                if (Directory.Exists(candidate))
                    return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// Resolves the offline node catalog JSON using two strategies:
    /// 1. vvvv_nodes_mcp.json next to the assembly (dotnet build copies it there).
    /// 2. ../vvvv_nodes_mcp.json from this source file (VL.MCP.HDE/vvvv_nodes_mcp.json),
    ///    copied there by the CopyKnowledgeToHdeDir MSBuild target.
    /// </summary>
    private static string? ResolveCatalogPath([CallerFilePath] string? sourceFile = null)
    {
        // Strategy 1: assembly-relative
        var assemblyDir = Path.GetDirectoryName(typeof(InProcessTools).Assembly.Location);
        if (assemblyDir is not null)
        {
            var candidate = Path.Combine(assemblyDir, "vvvv_nodes_mcp.json");
            if (File.Exists(candidate))
                return candidate;
        }

        // Strategy 2: package-relative (editable mode)
        if (sourceFile is not null)
        {
            var srcDir = Path.GetDirectoryName(sourceFile);
            if (srcDir is not null)
            {
                var candidate = Path.GetFullPath(Path.Combine(srcDir, "..", "vvvv_nodes_mcp.json"));
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        return null;
    }

    public async Task<object> DispatchAsync(string toolName, string paramsJson)
    {
        using var jdoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(paramsJson) ? "{}" : paramsJson);
        var p = jdoc.RootElement;

        string  Str    (string key, string def = "") =>
            p.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? def : def;
        bool    Bool   (string key, bool def = false) =>
            p.TryGetProperty(key, out var v) ? v.ValueKind == JsonValueKind.True ? true : v.ValueKind == JsonValueKind.False ? false : def : def;
        int     Int    (string key, int def = 0) =>
            p.TryGetProperty(key, out var v) && v.TryGetInt32(out var i) ? i : def;
        int?    NullInt(string key) =>
            p.TryGetProperty(key, out var v) && v.TryGetInt32(out var i) ? i : (int?)null;

        try
        {
            switch (toolName)
            {
                case "build_patch":
                    return await _builder.BuildAsync(Str("spec"));

                case "search_nodes_live":
                {
                    var r = await _loopback.SearchLiveNodesAsync(Str("query"), NE(Str("category")),
                        Math.Clamp(Int("limit", 20), 1, 100), Bool("includePins"), NE(Str("visibility")));
                    return r ?? (object)new { error = "live node endpoint unavailable" };
                }
                case "get_node_details_live":
                {
                    var r = await _loopback.LookupLiveNodeAsync(Str("name"), NE(Str("category")), Bool("includeHidden", true));
                    return r ?? (object)new { error = "live node endpoint unavailable" };
                }
                case "batch_lookup_nodes_live":
                {
                    List<(string Name, string? Category)> items;
                    try
                    {
                        items = new();
                        using var arr = JsonDocument.Parse(Str("nodesJson", "[]"));
                        foreach (var el in arr.RootElement.EnumerateArray())
                        {
                            if (el.ValueKind == JsonValueKind.String)
                                items.Add((el.GetString()!, null));
                            else
                            {
                                var n = el.TryGetProperty("name", out var np) ? np.GetString() : null;
                                var c = el.TryGetProperty("category", out var cp) ? cp.GetString() : null;
                                if (n is not null) items.Add((n, c));
                            }
                        }
                    }
                    catch (Exception ex) { return new { error = $"Failed to parse nodesJson: {ex.Message}" }; }
                    if (items.Count == 0) return new { error = "No nodes specified." };
                    var r = await _loopback.BatchLookupLiveNodesAsync(items);
                    return r ?? (object)new { error = "batch lookup endpoint unavailable" };
                }
                case "refresh_live_nodes":
                {
                    var r = await _loopback.RefreshLiveNodesAsync();
                    return r ?? (object)new { error = "live node endpoint unavailable" };
                }

                case "search_nodes":
                {
                    if (!_catalog.IsLoaded) return new { error = "Offline catalog not loaded yet — use search_nodes_live." };
                    var results = _catalog.Search(Str("query"), NE(Str("category")), Math.Clamp(Int("limit", 25), 1, 100));
                    return new { query = Str("query"), category = NE(Str("category")), resultCount = results.Count,
                        nodes = results.Select(r => new { r.Node.Name, r.Node.FullName, r.Node.Category,
                            type = r.Node.Type.ToString(), r.Node.Source, r.Node.Summary,
                            visibility = GetOfflineVisibility(r.Node), score = Math.Round(r.Score, 1) }) };
                }
                case "get_node_details":
                {
                    if (!_catalog.IsLoaded) return new { error = "Offline catalog not loaded yet — use get_node_details_live." };
                    var nodes = _catalog.FindTolerant(Str("name"));
                    if (!nodes.Any()) return new { error = $"No node found: '{Str("name")}'.", suggestion = "Try search_nodes." };
                    return new { name = Str("name"), matchCount = nodes.Count,
                        nodes = nodes.Select(n => new { n.Name, n.FullName, n.Category, type = n.Type.ToString(),
                            n.Source, n.Summary, n.Remarks, n.Tags, n.IsGeneric, n.HasState,
                            visibility = GetOfflineVisibility(n), n.Inputs, n.Outputs }) };
                }
                case "list_categories":
                {
                    if (!_catalog.IsLoaded) return new { error = "Offline catalog not loaded yet." };
                    var cats = _catalog.GetCategories(NE(Str("prefix")));
                    return new { prefix = NE(Str("prefix")), count = cats.Count, categories = cats };
                }
                case "list_packages":
                {
                    if (!_catalog.IsLoaded) return new { error = "Offline catalog not loaded yet." };
                    var packs = _catalog.GetPackages();
                    return new { count = packs.Count, packages = packs };
                }

                case "read_patch":
                {
                    var patch = _reader.ReadPatch(Str("filePath"));
                    return new { file = Path.GetFileName(Str("filePath")), documentId = patch.DocumentId,
                        languageVersion = patch.LanguageVersion,
                        dependencies = patch.Dependencies.Select(d => new { d.Location, d.Version }),
                        nodes = patch.AllNodes.Select(n => new { n.Id, name = n.Reference.NodeName ?? n.Name,
                            category = n.Reference.LastCategoryFullName, dependency = n.Reference.LastDependency,
                            kind = n.Reference.Kind, n.Bounds,
                            pins = n.Pins.Where(pp => !pp.IsHidden).Select(pp => new { pp.Name, pp.Kind, pp.DefaultValue }) }),
                        pads = patch.AllPads.Select(pp => new { pp.Id, type = pp.TypeName, pp.Value, pp.IsIOBox }),
                        connections = patch.Links.Select(l => new { l.SourceId, l.TargetId }),
                        stats = new { nodeCount = patch.AllNodes.Count, padCount = patch.AllPads.Count, linkCount = patch.Links.Count } };
                }
                case "explain_patch":
                {
                    var patch = _reader.ReadPatch(Str("filePath"));
                    return new { explanation = _explainer.ExplainPatch(patch, Str("filePath")) };
                }
                case "list_patch_dependencies":
                {
                    var patch = _reader.ReadPatch(Str("filePath"));
                    return new { dependencies = patch.Dependencies.Select(d => new { d.Location, d.Version }), count = patch.Dependencies.Count };
                }

                case "create_patch":
                {
                    var filePath = Str("filePath");
                    if (File.Exists(filePath)) return new { error = $"File already exists: {filePath}." };
                    var deps = Str("dependencies", "VL.CoreLib").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                    var patchDoc = _writer.CreateDocument(Str("category", "Main"), dependencies: deps);
                    _writer.SaveDocument(patchDoc, filePath);
                    var openedInEditor = false;
                    if (Str("mode", "file").Equals("editor", StringComparison.OrdinalIgnoreCase))
                    {
                        var res = await _loopback.OpenDocumentAsync(filePath);
                        openedInEditor = res?.Success ?? false;
                    }
                    return new { success = true, filePath, category = Str("category", "Main"), dependencies = deps, openedInEditor,
                        message = "Patch created. Prefer build_patch to add a whole connected subgraph in one call." };
                }
                case "add_node":
                {
                    var filePath = Str("filePath"); var nodeName = Str("nodeName");
                    var category = NE(Str("category")); var dep = NE(Str("dependency"));
                    var nodeKind = NE(Str("nodeKind")); var pinsArg = NE(Str("pins"));
                    var bounds = NE(Str("bounds")); var verify = Bool("verify", true);

                    var xdoc = _writer.LoadDocument(filePath);
                    var resolution = await _resolver.ResolveAsync(nodeName, category);
                    string? resolvedCat = category, resolvedDep = dep, resolvedKind = nodeKind;
                    List<(string Name, string Kind)>? pinList = null;
                    string? resolutionNote = null;

                    if (resolution.Found)
                    {
                        var r = resolution.Node!;
                        resolvedCat ??= r.Category; resolvedDep ??= r.DependencyFile; resolvedKind ??= r.XmlNodeKind;
                        if (pinsArg is null)
                        {
                            pinList = new();
                            if (resolvedKind == "ProcessAppFlag") pinList.Add(("Node Context", "InputPin:hidden"));
                            pinList.AddRange(r.Inputs.Select(pp => (pp.Name, pp.IsHidden ? "InputPin:hidden" : "InputPin")));
                            pinList.AddRange(r.Outputs.Select(pp => (pp.Name, pp.IsHidden ? "OutputPin:hidden" : "OutputPin")));
                        }
                        if (!string.IsNullOrEmpty(r.Package)) _writer.AddDependency(xdoc, r.Package);
                    }
                    else resolutionNote = $"Node '{nodeName}' could not be resolved.";

                    if (resolvedCat is null || resolvedDep is null)
                        return new { error = $"Cannot determine category/dependency for '{nodeName}'.", suggestions = resolution.Suggestions };

                    if (pinsArg is not null)
                        pinList = pinsArg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                            .Select(pp => { var parts = pp.Split(':', 2); return (parts[0].Trim(), parts.Length > 1 ? parts[1].Trim() : "InputPin"); }).ToList();

                    var addResult = _writer.AddNode(xdoc, nodeName, resolvedCat, resolvedDep, pinList, resolvedKind, bounds);
                    _writer.SaveDocument(xdoc, filePath);

                    object? verification = null;
                    if (verify)
                    {
                        await _loopback.ReloadFileAsync(filePath);
                        await Task.Delay(700);
                        var errors = await _loopback.GetErrorsAsync();
                        if (errors is not null)
                        {
                            var errs = errors.Where(e => e.Severity?.Contains("Error", StringComparison.OrdinalIgnoreCase) ?? true)
                                .Take(3).Select(e => new { e.Message, e.Location }).ToList();
                            verification = new { compileErrors = errs.Count, errors = errs };
                        }
                    }
                    return new { success = true, nodeId = addResult.NodeId, pinIds = addResult.PinIds,
                        resolved = resolution.Found ? new { resolution.Node!.FullName, kind = resolvedKind, package = resolution.Node.Package, resolution.Node.Origin } : null,
                        resolutionNote, verification, message = $"Node '{nodeName}' added." };
                }
                case "add_pad":
                {
                    var xdoc = _writer.LoadDocument(Str("filePath"));
                    var r = _writer.AddPad(xdoc, Str("typeName"), NE(Str("value")), bounds: NE(Str("bounds")));
                    _writer.SaveDocument(xdoc, Str("filePath"));
                    return new { success = true, padId = r.PadId, typeName = Str("typeName"), value = NE(Str("value")) };
                }
                case "connect_pins":
                {
                    var xdoc = _writer.LoadDocument(Str("filePath"));
                    var nodeIds = xdoc.Descendants("Node").Select(n => n.Attribute("Id")?.Value)
                        .Where(id => id is not null).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    if (nodeIds.Contains(Str("sourceId")))
                        return new { success = false, error = $"sourceId '{Str("sourceId")}' is a NODE id, not a pin id." };
                    if (nodeIds.Contains(Str("targetId")))
                        return new { success = false, error = $"targetId '{Str("targetId")}' is a NODE id, not a pin id." };
                    var linkId = _writer.AddLink(xdoc, Str("sourceId"), Str("targetId"));
                    _writer.SaveDocument(xdoc, Str("filePath"));
                    return new { success = true, linkId, sourceId = Str("sourceId"), targetId = Str("targetId") };
                }
                case "remove_node":
                {
                    var xdoc = _writer.LoadDocument(Str("filePath"));
                    _writer.RemoveNode(xdoc, Str("nodeId"));
                    _writer.SaveDocument(xdoc, Str("filePath"));
                    return new { success = true, message = $"Node {Str("nodeId")} removed." };
                }
                case "remove_link":
                {
                    var xdoc = _writer.LoadDocument(Str("filePath"));
                    _writer.RemoveLink(xdoc, Str("linkId"));
                    _writer.SaveDocument(xdoc, Str("filePath"));
                    return new { success = true, message = $"Link {Str("linkId")} removed." };
                }
                case "set_value":
                {
                    var xdoc = _writer.LoadDocument(Str("filePath"));
                    if (Str("elementType", "pad") == "pin")
                        _writer.SetPinDefault(xdoc, Str("elementId"), Str("value"));
                    else
                        _writer.SetPadValue(xdoc, Str("elementId"), Str("value"));
                    _writer.SaveDocument(xdoc, Str("filePath"));
                    return new { success = true, message = $"Value set to '{Str("value")}'." };
                }

                case "list_knowledge":
                {
                    if (!_knowledge.IsLoaded) return new { error = "Knowledge base not loaded yet — try again in a moment." };
                    var files = _knowledge.ListFiles();
                    return new { count = files.Count, documents = files.Select(f => new { f.Name, f.Description }) };
                }
                case "read_knowledge":
                {
                    if (!_knowledge.IsLoaded) return new { error = "Knowledge base not loaded yet — try again in a moment." };
                    var file = _knowledge.GetFile(Str("name"));
                    if (file is null)
                    {
                        var available = _knowledge.ListFiles().Select(f => f.Name).ToArray();
                        return new { error = $"Knowledge file '{Str("name")}' not found.", available };
                    }
                    return new { name = file.Name, description = file.Description, content = file.Content };
                }
                case "search_knowledge":
                {
                    if (!_knowledge.IsLoaded) return new { error = "Knowledge base not loaded yet — try again in a moment." };
                    var results = _knowledge.Search(Str("query"), Math.Clamp(Int("limit", 3), 1, 10));
                    return new { query = Str("query"), resultCount = results.Count,
                        results = results.Select(r => new { r.Name, r.Description, r.Snippet, score = Math.Round(r.Score, 1) }) };
                }

                case "list_templates":
                {
                    if (!_templates.IsLoaded) return new { error = "Templates not loaded yet — try again in a moment." };
                    var list = _templates.ListTemplates(NE(Str("category")));
                    return new { count = list.Count,
                        templates = list.Select(t => new { t.RelativePath, t.Category, t.Name, t.Extension, t.Description }) };
                }
                case "get_template":
                {
                    if (!_templates.IsLoaded) return new { error = "Templates not loaded yet — try again in a moment." };
                    var tmpl = _templates.GetTemplate(Str("path"));
                    if (tmpl is null)
                    {
                        var available = _templates.ListTemplates().Select(t => t.RelativePath).ToArray();
                        return new { error = $"Template not found: '{Str("path")}'", available_paths = available };
                    }
                    return new { path = tmpl.RelativePath, category = tmpl.Category, name = tmpl.Name, extension = tmpl.Extension, content = tmpl.Content };
                }

                case "create_csharp_plugin":
                {
                    var inputList = ParseTypedParams(Str("inputs")); var outputList = ParseTypedParams(Str("outputs"));
                    GeneratedPlugin plugin;
                    if (Str("pluginType", "operation") == "process")
                    {
                        var stateList = NE(Str("stateFields")) is not null ? ParseTypedParams(Str("stateFields")) : null;
                        plugin = _pluginGen.GenerateProcessPlugin(Str("name"), Str("namespaceName"), Str("outputDirectory"), inputList, outputList, stateList, NE(Str("summary")));
                    }
                    else
                        plugin = _pluginGen.GenerateOperationPlugin(Str("name"), Str("namespaceName"), Str("outputDirectory"), inputList, outputList, NE(Str("summary")));
                    _pluginGen.SavePlugin(plugin);
                    return new { success = true, pluginType = Str("pluginType", "operation"),
                        files = new { csproj = plugin.CsprojPath, cs = plugin.CsFilePath },
                        csContent = plugin.CsContent, message = $"Plugin '{Str("name")}' created." };
                }
                case "create_shader":
                {
                    var shaderType = Str("shaderType", "texturefx").ToLowerInvariant();
                    GeneratedShader shader = shaderType switch
                    {
                        "texturefx" or "texture" or "filter" => _shaderGen.GenerateTextureFX(Str("name"), Str("outputDirectory"), NE(Str("description")), Str("variant", "filter")),
                        "compute"   or "computefx"           => _shaderGen.GenerateComputeShader(Str("name"), Str("outputDirectory"), NE(Str("description"))),
                        "draw"      or "drawfx"              => _shaderGen.GenerateDrawFX(Str("name"), Str("outputDirectory"), NE(Str("description"))),
                        "shaderfx"  or "shader"              => _shaderGen.GenerateShaderFX(Str("name"), Str("outputDirectory"), NE(Str("description"))),
                        _ => throw new ArgumentException($"Unknown shader type '{shaderType}'.")
                    };
                    _shaderGen.SaveShader(shader);
                    return new { success = true, shaderType, variant = Str("variant", "filter"), filePath = shader.FilePath, content = shader.Content };
                }

                case "search_practical":
                {
                    if (!_searchIndex.IsReady) return new { error = "Practical knowledge index not ready. Run index-help-patches.ps1 / scrape-forum.ps1 first." };
                    var results = _searchIndex.SearchPractical(Str("query"), NE(Str("source")), Math.Clamp(Int("limit", 10), 1, 30));
                    return new { query = Str("query"), source = NE(Str("source")), count = results.Count,
                        results = results.Select(r => new { r.Source, r.Title, r.Snippet, code = NE(r.CodeSnippet), r.Url, r.Author, score = Math.Round(r.Score, 3) }) };
                }
                case "get_index_stats":
                {
                    if (!_searchIndex.IsReady) return new { error = "Search index not initialised yet — try again in a moment." };
                    var (knowledge, nodes, practical) = _searchIndex.GetStats();
                    return new { knowledge, nodes, practical, status = "ready" };
                }

                case "read_file":
                {
                    var filePath = Str("filePath");
                    if (!File.Exists(filePath)) return new { error = $"File not found: {filePath}" };
                    var ext = Path.GetExtension(filePath);
                    var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                        { ".vl",".cs",".csproj",".sln",".sdsl",".hlsl",".json",".xml",".txt",".md",".fsx",".nuspec",".config",".props",".targets",".yaml",".yml" };
                    if (!allowed.Contains(ext)) return new { error = $"Unsupported file type: {ext}" };
                    var lines = File.ReadAllLines(filePath);
                    var totalLines = lines.Length;
                    int start = Math.Max(0, (NullInt("startLine") ?? 1) - 1);
                    int end   = Math.Min(totalLines, NullInt("endLine") ?? totalLines);
                    if (end - start > 500) end = start + 500;
                    return new { file = Path.GetFileName(filePath), path = filePath, extension = ext, totalLines,
                        shownLines = new { from = start + 1, to = end }, truncated = end < totalLines,
                        content = string.Join("\n", lines[start..end]) };
                }
                case "list_directory":
                {
                    var dirPath = Str("directoryPath");
                    if (!Directory.Exists(dirPath)) return new { error = $"Directory not found: {dirPath}" };
                    var extFilter = NE(Str("extensionFilter"));
                    var dirs = Directory.GetDirectories(dirPath)
                        .Select(d => new { name = Path.GetFileName(d), type = "directory" }).OrderBy(d => d.name).ToList();
                    var filesQ = Directory.GetFiles(dirPath).AsEnumerable();
                    if (extFilter is not null) filesQ = filesQ.Where(f => Path.GetExtension(f).Equals(extFilter, StringComparison.OrdinalIgnoreCase));
                    var files = filesQ.Select(f => new { name = Path.GetFileName(f), type = "file", extension = Path.GetExtension(f), sizeBytes = new FileInfo(f).Length })
                        .OrderBy(f => f.name).ToList();
                    return new { path = dirPath, filter = extFilter, directories = dirs, files, totalDirectories = dirs.Count, totalFiles = files.Count };
                }

                default:
                    return new { error = $"Unknown in-process tool: {toolName}" };
            }
        }
        catch (FileNotFoundException ex) { return new { error = $"File not found: {ex.FileName ?? ex.Message}" }; }
        catch (Exception ex)             { return new { error = ex.Message }; }
    }

    private static string? NE(string s) => string.IsNullOrWhiteSpace(s) ? null : s;

    private static string GetOfflineVisibility(VvvvNode node)
    {
        var aspects = new[] { "Internal", "Advanced", "Experimental", "Obsolete" };
        foreach (var aspect in aspects)
            if (node.FullName.Contains($"({aspect})", StringComparison.OrdinalIgnoreCase))
                return aspect.ToLowerInvariant();
        foreach (var segment in node.Category.Split('.'))
            foreach (var aspect in aspects)
                if (segment.Equals(aspect, StringComparison.OrdinalIgnoreCase))
                    return aspect.ToLowerInvariant();
        return "default";
    }

    private static List<(string Name, string Type)> ParseTypedParams(string paramStr)
    {
        if (string.IsNullOrWhiteSpace(paramStr)) return [];
        return paramStr.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(pp => { var parts = pp.Split(':', 2); return (parts[0].Trim(), parts.Length > 1 ? parts[1].Trim() : "float"); })
            .ToList();
    }
}
