namespace VvvvMcp;

/// <summary>
/// Tier-0 knowledge: the MCP server instructions, injected once at initialize.
/// This is the "pointed start" — the golden workflow + the rules that prevent the
/// most failures + a map of when to read which knowledge file. Keep it DENSE:
/// every token here lives in the model's context for the whole session.
///
/// The full tiered model:
///   Tier 0  this string (once, always on)
///   Tier 1  tool descriptions (per-turn, behavioral)
///   Tier 2  conditional hints inside tool results (only when relevant)
///   Tier 3  search_knowledge / search_practical (long tail, on demand)
///   Tier 4  read_knowledge full files (deep dives only)
/// </summary>
internal static class ServerInstructions
{
    public const string Text =
        "vvvv gamma MCP. VL = visual .NET dataflow; .vl files are XML; programs run live at ~60fps.\n" +
        "WORKFLOW: prefer build_patch — one call builds a connected subgraph (nodes+pads+links+deps+layout+verify) " +
        "with pins/types resolved from the live vvvv registry. Use add_node/connect_pins only for trivial single edits. " +
        "Wire into an existing patch by passing existing pin IDs (from read_patch) as link endpoints. " +
        "NEW PATCHES: vvvv keeps new sketches in memory only until the user presses Ctrl+S; " +
        "build_patch detects a missing file and auto-saves it via the bridge first (result: savedFirst:true). " +
        "If the bridge is down the fallback creates a fresh document — the editor cannot match it, so the patch " +
        "won't appear; tell the user to save (Ctrl+S) and retry.\n" +
        "RULES: Link Ids=\"outputId,inputId\" (source first). NugetDependency is a child of Document, after </Patch>. " +
        "Node Bounds height=19 (single-line) or 26 (two-line: record/class-method nodes that show a type subtitle). " +
        "Width = max(pin_width, text_width+12) where pin_width=5+20*(n-1), n=max(effIn,effOut). " +
        "Stateful process nodes=ProcessAppFlag, stateless operations=OperationCallFlag. " +
        "Pin groups auto-index (Child→Child 2). State outputs and Node Context are hidden by default.\n" +
        "NODES: search_nodes_live/get_node_details_live when the bridge is up (exact pins+real types); " +
        "search_nodes/get_node_details offline otherwise (types may be 'Object' — trust names). " +
        "Add a category hint when a name is ambiguous ('Box' in 'Stride.Models').\n" +
        "MINIMALISM: Never create a pad (IOBox) unless the value needs live interactive control " +
        "AND is non-default — use node.values for any static non-default pin value instead. " +
        "Do NOT create pads for pins already at their default (Size=1,1,1 Tessellation=1 Alpha=1 etc.). " +
        "Unconnected pins keep their default (Material=default PBR, Color=white, Enabled=true). " +
        "Never insert * by 1 or + 0 as 'speed control' — LFO.Period IS the speed control. " +
        "Prefer the fewest nodes; the user can add tweaking nodes later.\n" +
        "STRIDE: Minimal scene chain (in order): entities → RootScene [Stride] → SceneWindow [Stride]. " +
        "RootScene is ALWAYS REQUIRED between any entity (Box, Sphere, …) and SceneWindow — it converts " +
        "Entity → SceneInstance; omitting it gives a type error on SceneWindow.Input. " +
        "Wire: Box.Entity → RootScene.Child, RootScene.Output → SceneWindow.Input. " +
        "ANGLE UNITS — two systems: " +
        "'3D.Transform' nodes (Rotate, Rotation (Successive), TransformSRT) take angles in CYCLES (0..1 = full turn) — wire LFO.Phase directly. " +
        "'3D.Matrix' nodes (RotationX/Y/Z, Rotation (Vector3)) take angles in RADIANS — multiply LFO.Phase by TwoPI first. " +
        "For continuous rotation prefer 'Rotation (Successive) [3D.Transform]' with values {\"Angular Delta\":\"0, 0, 0.003\"} (Z-axis, ~1 rpm). No LFO needed. " +
        "For LFO-driven one-shot rotation use 'Rotate [3D.Transform]' (Rotation:Vector3 in cycles) — NOT Rotation[3D.Matrix]. " +
        "Read vl-common-graphs for exact Stride pin names before building any Stride scene.\n" +
        "KNOWLEDGE (read once, only when the task needs it): vl-quickref=orientation; " +
        "vl-common-graphs=pin-level patterns (Stride scene, Skia, channels, TextureFX, Fuse); " +
        "vl-building-blocks=definitions/regions/pads/XML; vl-project-architecture=multi-doc projects; " +
        "vl-file-format=full XML spec; vvvv-internals-advanced=bridge/reflection (advanced). " +
        "Use search_knowledge/search_practical for the long tail instead of reading whole files.\n" +
        "VERIFY: build_patch already reloads + reports compile errors for the document. " +
        "After manual edits call get_vvvv_errors(filePath). Errors carry elementId == the XML Id of the faulty node.";
}
