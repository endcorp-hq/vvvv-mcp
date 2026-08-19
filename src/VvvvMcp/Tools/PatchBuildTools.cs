using System.ComponentModel;
using ModelContextProtocol.Server;
using VvvvMcp.Core.Services;

namespace VvvvMcp.Tools;

[McpServerToolType]
public class PatchBuildTools
{
    private readonly PatchBuilderService _builder;

    public PatchBuildTools(PatchBuilderService builder)
    {
        _builder = builder;
    }

    [McpServerTool(Name = "build_patch")]
    [Description(
        "Build a whole connected subgraph in ONE call — the primary way to create patch content. " +
        "Resolves every node against the live vvvv registry (exact pins + types) or the offline catalog, " +
        "adds missing NuGet dependencies, declares all pins, auto-layouts by dataflow, wires all links " +
        "(pin groups auto-index: 'Child' → 'Child 2'), sets values, saves once, reloads in vvvv and reports compile errors. " +
        "Pre-validates the spec and AUTO-FIXES correctable issues (e.g. inserts missing RootScene, catches radians/cycles errors). " +
        "Node resolution always searches all visibility tiers — NO need to pre-search with search_nodes_live. " +
        "Call build_patch DIRECTLY without looking up pin names first. " +
        "Spec is a JSON object: { filePath, nodes: [{ key, name, category?, package?, kind?, bounds?, values? {pin:val} }], " +
        "pads: [{ key, type, value?, bounds? }], links: [{ from, to }], verify?, open?, verbosity?, skipUnresolvable?, autoFix? }. " +
        "Link endpoints: 'key.Pin Name', 'key' (first output/input), or an existing 22-char pin id from read_patch " +
        "— so a new subgraph can be wired INTO the existing patch in the same call. " +
        "Nodes are looked up by name; add 'category' when ambiguous (e.g. 'Box' in 'Stride.Models'). " +
        "Set skipUnresolvable:true to place all resolvable nodes even if some names are not found (unresolved ones appear in 'skippedNodes' in the response). " +
        "autoFix (default true): auto-applies correctable fixes like inserting RootScene; result shows 'autoFixesApplied'. Set false to get error details instead. " +
        "ROTATION IDIOM (minimal 4-node rotating box — use this directly, no node lookups needed): " +
        "{ filePath: '...', nodes: [{key:'rot',name:'Rotation (Successive)',category:'3D.Transform',values:{\"Angular Delta\":\"0, 0.003, 0\"}},{key:'box',name:'Box',category:'Stride.Models'},{key:'root',name:'RootScene',category:'Stride'},{key:'win',name:'SceneWindow',category:'Stride'}], " +
        "links: [{from:'rot.Output',to:'box.Transformation'},{from:'box.Entity',to:'root.Child'},{from:'root.Output',to:'win.Input'}] } " +
        "Angular Delta is in cycles/frame (0.003 ≈ 1 rpm). No LFO, no multiply by 2π, no camera, no material required. " +
        "NEVER multiply by 2π — vvvv uses CYCLES (0..1 = full turn) natively. ")]
    public async Task<object> BuildPatch(
        [Description("JSON build spec (see tool description). nodes:[] with only links is valid — batch-connects existing pins.")] string spec)
    {
        try
        {
            return await _builder.BuildAsync(spec);
        }
        catch (Exception ex)
        {
            return new { success = false, error = $"build_patch failed: {ex.Message}" };
        }
    }
}
