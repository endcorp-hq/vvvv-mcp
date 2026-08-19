using System.ComponentModel;
using ModelContextProtocol.Server;
using VvvvMcp.Core.Models;
using VvvvMcp.Core.Services;

namespace VvvvMcp.Tools;

[McpServerToolType]
public class NodeCatalogTools
{
    private readonly NodeCatalogService _catalog;
    private readonly BridgeClientService _bridge;

    public NodeCatalogTools(NodeCatalogService catalog, BridgeClientService bridge)
    {
        _catalog = catalog;
        _bridge = bridge;
    }

    [McpServerTool(Name = "search_nodes_live")]
    [Description("""
        Search the LIVE node registry of the running vvvv instance — ground truth with exact pin names and real types.
        Prefer this over search_nodes when the bridge is connected. Returns nodes the user can actually place right now.

        *** DO NOT call this before build_patch to look up pin names. ***
        build_patch resolves every node's pins from the live registry INTERNALLY — call build_patch directly.
        Only use this tool when you genuinely don't know a node's name or category.

        ROTATION IDIOM (use without searching): Rotation (Successive) [3D.Transform] with
        values {"Angular Delta":"0, 0.003, 0"} → Box.Transformation. No LFO, no multiply by 2π needed.
        vvvv uses CYCLES (0..1 = full turn) — NEVER multiply by 2π or convert to radians.

        EFFICIENCY: Set includePins=true to get all pin names/types in the same call and avoid follow-up get_node_details_live calls.
        VISIBILITY: By default only returns hi-level (default) nodes. Use visibility='advanced' to include low-level nodes,
        or visibility='all' to include experimental and obsolete nodes too.
        """)]
    public async Task<object> SearchNodesLive(
        [Description("Search query — node name, category, or keyword (e.g. 'Transform', 'Box', 'oscillator')")] string query,
        [Description("Optional: filter by category prefix (e.g. '3D.Transform', 'Stride')")] string? category = null,
        [Description("Maximum results (default 20, max 100)")] int limit = 20,
        [Description("Include full pin lists with types — avoids separate get_node_details_live calls (default false)")] bool includePins = false,
        [Description("Visibility filter: 'default' (hi-level only, default), 'advanced' (include low-level/advanced nodes), 'all' (include experimental and obsolete too)")] string? visibility = null)
    {
        if (!await _bridge.CheckAvailabilityAsync())
            return new { error = "Bridge not connected — use search_nodes (offline catalog) instead." };

        var result = await _bridge.SearchLiveNodesAsync(query, category, Math.Clamp(limit, 1, 100), includePins, visibility);
        if (result is null)
            return new { error = "Live node endpoint not available — the bridge in vvvv needs an update (VL.MCP.HDE ≥ 0.3). Falling back recommended: search_nodes." };

        return new
        {
            query,
            category,
            visibility = visibility ?? "default",
            total = result.Total,
            count = result.Count,
            nodes = result.Nodes.Select(n => includePins
                ? (object)new
                {
                    n.Name, n.FullName, n.Category, n.Kind, n.Package,
                    visibility = n.Visibility,
                    accessor = n.Accessor == true ? true : (bool?)null,
                    inputs = n.Inputs.Select(p => new
                    {
                        p.Name, p.Type, p.DefaultValue, p.IsPinGroup,
                        hidden = p.Hidden ? true : (bool?)null,
                        optional = p.Optional ? true : (bool?)null,
                        state = p.State ? true : (bool?)null
                    }),
                    outputs = n.Outputs.Select(p => new
                    {
                        p.Name, p.Type, p.IsPinGroup,
                        hidden = p.Hidden ? true : (bool?)null,
                        optional = p.Optional ? true : (bool?)null,
                        state = p.State ? true : (bool?)null
                    })
                }
                : (object)new
                {
                    n.Name, n.FullName, n.Category, n.Kind, n.Package,
                    visibility = n.Visibility,
                    accessor = n.Accessor == true ? true : (bool?)null
                })
        };
    }

    [McpServerTool(Name = "get_node_details_live")]
    [Description("""
        Get exact pin names, real pin types and defaults for a node from the LIVE vvvv registry.
        Use before wiring when unsure about pin names. Falls back gracefully with suggestions when not found.
        NOTE: If you already have the nodes you need from search_nodes_live with includePins=true, you don't need this tool.
        For looking up multiple nodes at once, prefer batch_lookup_nodes_live.
        Searches across ALL visibility levels by default (advanced, experimental, obsolete) because when you know
        a node's name you want to find it regardless of tier. Pass includeHidden=false to restrict to hi-level only.
        """)]
    public async Task<object> GetNodeDetailsLive(
        [Description("Exact node name (e.g. 'TransformSRT', 'Box', 'LFO')")] string name,
        [Description("Optional category hint to disambiguate (e.g. 'Stride.Models')")] string? category = null,
        [Description("Search across all visibility levels including advanced/experimental/obsolete (default true — finds nodes the user explicitly names regardless of tier)")] bool includeHidden = true)
    {
        if (!await _bridge.CheckAvailabilityAsync())
            return new { error = "Bridge not connected — use get_node_details (offline catalog) instead." };

        var result = await _bridge.LookupLiveNodeAsync(name, category, includeHidden);
        if (result is null)
            return new { error = "Live node endpoint not available — update the bridge (VL.MCP.HDE ≥ 0.3)." };

        if (!result.Found)
            return new { found = false, name, suggestions = result.Suggestions };

        return new
        {
            found = true,
            matchCount = result.MatchCount,
            nodes = result.Nodes.Select(n => new
            {
                n.Name,
                n.FullName,
                n.Category,
                n.Kind,
                n.Package,
                n.SourceFile,
                visibility = n.Visibility,
                accessor = n.Accessor == true ? true : (bool?)null,
                inputs = n.Inputs.Select(p => new
                {
                    p.Name, p.Type, p.DefaultValue, p.IsPinGroup,
                    hidden = p.Hidden ? true : (bool?)null,
                    optional = p.Optional ? true : (bool?)null,
                    state = p.State ? true : (bool?)null
                }),
                outputs = n.Outputs.Select(p => new
                {
                    p.Name, p.Type, p.IsPinGroup,
                    hidden = p.Hidden ? true : (bool?)null,
                    optional = p.Optional ? true : (bool?)null,
                    state = p.State ? true : (bool?)null
                })
            })
        };
    }

    [McpServerTool(Name = "batch_lookup_nodes_live")]
    [Description("""
        Look up multiple nodes by exact name in one call — much more efficient than calling get_node_details_live repeatedly.
        Use when you already know which nodes you need for a patch and want their pin details all at once.
        Returns full pin details (names, types, defaults, hidden/optional/state flags) for each node.
        """)]
    public async Task<object> BatchLookupNodesLive(
        [Description("List of node names to look up. Each entry is either a name string or {name, category?} object. Example: '[\"LFO\",{\"name\":\"Box\",\"category\":\"Stride.Models\"}]'")] string nodesJson)
    {
        if (!await _bridge.CheckAvailabilityAsync())
            return new { error = "Bridge not connected." };

        // Parse the input — accept JSON array of strings or {name,category?} objects
        List<(string Name, string? Category)> items;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(nodesJson);
            items = new List<(string, string?)>();
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    items.Add((el.GetString()!, null));
                }
                else
                {
                    var n = el.TryGetProperty("name", out var np) ? np.GetString() : null;
                    var c = el.TryGetProperty("category", out var cp) ? cp.GetString() : null;
                    if (n != null) items.Add((n, c));
                }
            }
        }
        catch (Exception ex)
        {
            return new { error = $"Failed to parse nodesJson: {ex.Message}. Expected JSON array like '[\"LFO\",{{\"name\":\"Box\",\"category\":\"Stride.Models\"}}]'" };
        }

        if (items.Count == 0)
            return new { error = "No nodes specified." };

        var results = await _bridge.BatchLookupLiveNodesAsync(items);
        if (results is null)
            return new { error = "Batch lookup endpoint not available — update the bridge (VL.MCP.HDE ≥ 0.3+). Use get_node_details_live per node instead." };

        return new
        {
            count = results.Count,
            results = results.Select(r => new
            {
                r.Name,
                found = r.Result?.Found ?? false,
                matchCount = r.Result?.MatchCount ?? 0,
                nodes = r.Result?.Nodes.Select(n => new
                {
                    n.Name, n.FullName, n.Category, n.Kind, n.Package, n.SourceFile,
                    visibility = n.Visibility,
                    inputs = n.Inputs.Select(p => new
                    {
                        p.Name, p.Type, p.DefaultValue, p.IsPinGroup,
                        hidden = p.Hidden ? true : (bool?)null,
                        optional = p.Optional ? true : (bool?)null,
                        state = p.State ? true : (bool?)null
                    }),
                    outputs = n.Outputs.Select(p => new
                    {
                        p.Name, p.Type, p.IsPinGroup,
                        hidden = p.Hidden ? true : (bool?)null,
                        optional = p.Optional ? true : (bool?)null,
                        state = p.State ? true : (bool?)null
                    })
                }),
                suggestions = r.Result?.Suggestions
            })
        };
    }

    [McpServerTool(Name = "refresh_live_nodes")]
    [Description("Rebuild the live node snapshot inside vvvv (e.g. after installing a new NuGet pack). Returns node count.")]
    public async Task<object> RefreshLiveNodes()
    {
        if (!await _bridge.CheckAvailabilityAsync())
            return new { error = "Bridge not connected." };

        var stats = await _bridge.RefreshLiveNodesAsync();
        if (stats is null)
            return new { error = "Live node endpoint not available — update the bridge (VL.MCP.HDE ≥ 0.3)." };

        return new
        {
            success = true,
            message = "Live node snapshot rebuild requested; it completes within a few frames.",
            stats.Nodes,
            stats.LastError
        };
    }

    [McpServerTool(Name = "search_nodes")]
    [Description("""
        Search the OFFLINE vvvv node catalog by name, category, or keyword.
        Compact candidate list (no pins — call get_node_details for pins). Prefer search_nodes_live when the bridge is up.
        Shows all patchable node types including method nodes on records/classes (e.g. 'Split (BezierSegment)').
        The 'visibility' field in results indicates: 'default' = standard hi-level node, 'advanced' = low-level,
        'experimental' = unstable/future, 'obsolete' = deprecated.
        The 'type' field: Process/Operation = standard nodes; Method = operation on a record/class; Getter/Setter = property accessors on types.
        """)]
    public object SearchNodes(
        [Description("Search query — node name, category, or keyword (e.g. 'Transform', 'Math', 'oscillator', 'Box')")] string query,
        [Description("Optional: filter by category prefix (e.g. '3D.Transform', 'Math', 'Stride')")] string? category = null,
        [Description("Maximum results to return (default 25, max 100)")] int limit = 25)
    {
        if (!_catalog.IsLoaded)
            return new { error = "Node catalog not loaded." };

        limit = Math.Clamp(limit, 1, 100);
        var results = _catalog.Search(query, category, limit);

        // Compact: pins live on get_node_details — search is for finding candidates.
        string? hint = null;
        if (results.Count == 0)
            hint = "No offline matches. Try search_nodes_live (bridge), a shorter query, or a category filter.";
        else if (results.Any(r => r.Node.Inputs.Any(p => p.Type == "Object")))
            hint = "Offline catalog: pin types may be 'Object'. get_node_details_live (bridge) has exact pins + real types.";

        return new
        {
            query,
            category,
            resultCount = results.Count,
            hint,
            nodes = results.Select(r => new
            {
                r.Node.Name,
                r.Node.FullName,
                r.Node.Category,
                r.Node.Type,
                r.Node.Source,
                r.Node.Summary,
                visibility = GetOfflineVisibility(r.Node),
                score = Math.Round(r.Score, 1)
            })
        };
    }

    [McpServerTool(Name = "get_node_details")]
    [Description("Get full details of a specific vvvv node by name. Tolerant: accepts exact names, full names ('Stride.Models.Box'), and variant forms ('Rotation (Successive)'). Returns all matching nodes (there may be multiple with the same name in different packages).")]
    public object GetNodeDetails(
        [Description("Node name (e.g. 'TransformSRT', 'Box', 'LFO', 'Rotation (Successive)')")] string name)
    {
        if (!_catalog.IsLoaded)
            return new { error = "Node catalog not loaded." };

        var nodes = _catalog.FindTolerant(name);
        if (!nodes.Any())
            return new { error = $"No node found with name '{name}'.", suggestion = "Try search_nodes to find similar nodes." };

        return new
        {
            name,
            matchCount = nodes.Count,
            nodes = nodes.Select(n => new
            {
                n.Name,
                n.FullName,
                n.Category,
                n.Type,
                n.Source,
                n.Summary,
                n.Remarks,
                n.Tags,
                n.IsGeneric,
                n.HasState,
                visibility = GetOfflineVisibility(n),
                n.Inputs,
                n.Outputs
            })
        };
    }

    [McpServerTool(Name = "list_categories")]
    [Description("List all node categories in the vvvv node catalog. Optionally filter by prefix.")]
    public object ListCategories(
        [Description("Optional category prefix to filter (e.g. '3D', 'Stride', 'Math')")] string? prefix = null)
    {
        if (!_catalog.IsLoaded)
            return new { error = "Node catalog not loaded." };

        var categories = _catalog.GetCategories(prefix);
        return new
        {
            prefix,
            count = categories.Count,
            categories
        };
    }

    [McpServerTool(Name = "list_packages")]
    [Description("List all available vvvv packages/libraries in the node catalog.")]
    public object ListPackages()
    {
        if (!_catalog.IsLoaded)
            return new { error = "Node catalog not loaded." };

        var packages = _catalog.GetPackages();
        return new
        {
            count = packages.Count,
            packages
        };
    }

    /// <summary>
    /// Derives the node browser visibility from the offline catalog node's category and fullName.
    /// The offline catalog doesn't have an explicit aspects field, but encodes visibility as
    /// path segments (e.g. "2D.Obsolete.GridPoints") or parenthesized version suffixes
    /// (e.g. "Cast (Advanced)").
    /// </summary>
    private static string GetOfflineVisibility(VvvvNode node)
    {
        var aspects = new[] { "Internal", "Advanced", "Experimental", "Obsolete" };

        // Check parenthesized aspect in fullName: "Cast (Advanced)" or "SomeNode (Experimental)"
        foreach (var aspect in aspects)
        {
            if (node.FullName.Contains($"({aspect})", StringComparison.OrdinalIgnoreCase))
                return aspect.ToLowerInvariant();
        }

        // Check each segment of the category path
        var segments = node.Category.Split('.');
        foreach (var segment in segments)
        {
            foreach (var aspect in aspects)
            {
                if (segment.Equals(aspect, StringComparison.OrdinalIgnoreCase))
                    return aspect.ToLowerInvariant();
            }
        }

        return "default";
    }
}
