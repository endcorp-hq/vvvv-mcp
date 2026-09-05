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
        "EFFICIENCY: build_patch resolves every node's pins from the live registry internally — do NOT call " +
        "search_nodes_live / get_node_details_live / batch_lookup_nodes_live before calling build_patch. " +
        "Go straight to build_patch. Node lookup is only needed when you genuinely don't know a node's name " +
        "or category. Do NOT read existing .vl files on disk to copy structure — they may contain bugs. " +
        "Call read_knowledge('vl-common-graphs') once for correct idioms (Stride scene chain, Skia, channels, " +
        "TextureFX) instead of searching for individual nodes.\n" +
        "RULES: Link Ids=\"outputId,inputId\" (source first). NugetDependency is a child of Document, after </Patch>. " +
        "Node Bounds height=19 (single-line) or 26 (two-line: record/class-method nodes that show a type subtitle). " +
        "Width = max(pin_width, text_width+12) where pin_width=5+20*(n-1), n=max(effIn,effOut). " +
        "Stateful process nodes=ProcessAppFlag, stateless operations=OperationCallFlag. " +
        "Pin groups auto-index (Child→Child 2). State outputs and Node Context are hidden by default.\n" +
        "ANGLES: ALL vvvv angles are in CYCLES (0..1 = full 360°). Both 3D.Transform and 3D.Matrix rotation nodes use cycles. " +
        "NEVER multiply by 2π or convert to radians — vvvv handles cycles natively everywhere. " +
        "LFO.Phase outputs 0..1 — wire directly to any rotation input.\n" +
        "VALUES: Multi-component values MUST use space after comma: '1, 1, 1' not '111' or '1,1,1'. " +
        "Wrong separators cause vvvv to misparse the value. Same for RGBA: '1, 0, 0, 1' not '1001'. " +
        "A Vector3 IOBox outputs Vector3 — it CANNOT connect to Float32 component pins (X, Y, Z of a Vector (Join)). " +
        "Use separate Float32 IOBoxes for individual components. Same rule for RGBA→float components.\n" +
        "NODES: search_nodes_live/get_node_details_live when the bridge is up (exact pins+real types); " +
        "search_nodes/get_node_details offline otherwise (types may be 'Object' — trust names). " +
        "Add a category hint when a name is ambiguous ('Box' in 'Stride.Models').\n" +
        "MINIMALISM: Never create a pad (IOBox) unless the value needs live interactive control " +
        "AND is non-default — use node.values for any static non-default pin value instead. " +
        "Do NOT create pads for pins already at their natural default. " +
        "Box defaults: Size=(1,1,1), Tessellation=1, Enabled=true. SceneWindow defaults: Clear=true, Enable Default Camera=true. " +
        "Writing these explicitly enlarges the pin with a 'modified' indicator — visual noise. " +
        "Never insert Identity [3D.Matrix] to start a transform chain — identity is the implicit default of any unlinked Matrix input. " +
        "Never multiply by 1 or add 0 as passthrough controls. " +
        "Prefer the fewest nodes; the user can add tweaking nodes later.\n" +
        "STRIDE: Minimal scene chain (in order): entities → RootScene [Stride] → SceneWindow [Stride]. " +
        "RootScene is ALWAYS REQUIRED between any entity (Box, Sphere, …) and SceneWindow — it converts " +
        "Entity → SceneInstance; omitting it gives a type error on SceneWindow.Input. " +
        "Wire: Box.Entity → RootScene.Child, RootScene.Output → SceneWindow.Input. " +
        "CAMERA: Never add Camera [Stride.Cameras] unless explicitly requested — SceneWindow has a built-in orbit camera (Enable Default Camera=true). " +
        "LIGHT: PBRMaterial is physically based and REQUIRES a DirectionalLight — the box renders completely BLACK without one. " +
        "ColorMaterial is UNLIT (flat color, ignores lighting) and does NOT need a light. " +
        "Rule: if the scene uses PBRMaterial (or any PBR variant), ALWAYS add DirectionalLight [Stride.Lights].Entity → RootScene.Child. " +
        "If the scene uses ColorMaterial only, a light is optional. " +
        "DirectionalLight default position/target/intensity are fine — never set extreme values. " +
        "MATERIAL CHOICE: For a simple colored box/sphere, prefer ColorMaterial (unlit, no light needed, simpler graph). " +
        "Use PBRMaterial when the user explicitly wants metallic/roughness/physically-based shading. " +
        "MATERIAL COLOR: Both ColorMaterial.Color and PBRMaterial.Color accept type GPU<RGBA>. " +
        "Connect RGBA (Join).Result DIRECTLY to .Color — NO ColorIn [Stride.Materials.Inputs] is needed. " +
        "ColorIn exists only when bridging from a reactive IChannel at runtime. " +
        "Never place a ColorIn node without connecting an RGBA source to its Value pin. " +
        "STATE vs OUTPUT: Every process node has a 'state output' (e.g. PBRMaterial outputs both 'State Output: PBRMaterial' and 'Output: Material'). " +
        "Always use the typed OUTPUT pin (.Output : Material) to feed downstream nodes like Box.Material. " +
        "The State Output is for direct instance manipulation, not for passing to other nodes. " +
        "ANGLE UNITS: All rotation nodes in vvvv use CYCLES (0..1 = full turn). " +
        "Both '3D.Transform' (Rotate, Rotation (Successive), TransformSRT) and '3D.Matrix' (RotationX/Y/Z, Rotation (Vector3)) " +
        "use cycles — wire LFO.Phase or any 0..1 value directly. NEVER convert to radians or degrees. " +
        "ROTATION IDIOM — rotating box (4 nodes, 3 links, no LFO needed): " +
        "nodes: {key:'rot',name:'Rotation (Successive)',category:'3D.Transform',values:{\"Angular Delta\":\"0, 0.003, 0\"}}, " +
        "{key:'box',name:'Box',category:'Stride.Models'}, " +
        "{key:'root',name:'RootScene',category:'Stride'}, " +
        "{key:'win',name:'SceneWindow',category:'Stride'} " +
        "links: rot.Output→box.Transformation, box.Entity→root.Child, root.Output→win.Input. " +
        "Angular Delta is in cycles/frame; 0.003 ≈ 1 rpm on Y. Use 0,0.003,0 for Y-axis, 0.003,0,0 for X, 0,0,0.003 for Z. " +
        "No LFO, no multiply, no camera, no material required for a minimal working scene.\n" +
        "ERROR RECOVERY: When build_patch produces compile errors, use remove_node on the wrong nodes in the SAME file, then re-run build_patch. " +
        "Never create a new file to work around errors — it breaks the document ID and ReloadAsync won't match. " +
        "Read vl-common-graphs for exact Stride pin names and patterns.\n" +
        "KNOWLEDGE (read once, only when the task needs it): vl-quickref=orientation; " +
        "vl-common-graphs=pin-level patterns (Stride scene, Skia, channels, TextureFX, Fuse); " +
        "vl-building-blocks=definitions/regions/pads/XML; vl-project-architecture=multi-doc projects; " +
        "vl-file-format=full XML spec; vvvv-internals-advanced=bridge/reflection (advanced). " +
        "Use search_knowledge/search_practical for the long tail instead of reading whole files.\n" +
        "VERIFY: build_patch already reloads + reports compile errors for the document. " +
        "After manual edits call get_vvvv_errors(filePath). Errors carry elementId == the XML Id of the faulty node.\n" +
        "KNOWLEDGE SOURCES — two systems, complementary roles:\n" +
        "  MCP (this server): search_knowledge/read_knowledge → gray book + official patterns (BM25 exact-match). " +
        "Best for: specific node names ('TransformSRT'), type rules, VL syntax, known-good idioms.\n" +
        "  MCP: search_practical(query, source='help-patch') → which .vl help files demonstrate a node. " +
        "Then get_help_patches(node) → absolute paths → read_patch(path) or explain_patch(path) to read them.\n" +
        "  MCP: search_practical(query, source='forum-solution' or 'forum-dev') → curated accepted solutions (BM25).\n" +
        "  OWUI RAG (query_knowledge_files, only when vvvv_knowledge KB is attached) → full forum/Matrix archive, " +
        "semantic search. Best for: conceptual queries ('how do spreads work?'), paraphrased how-to questions.\n" +
        "ROUTING RULE: node name or API term → MCP FTS5 first. Conceptual/how-to → OWUI RAG. Complex → call both.";
}
