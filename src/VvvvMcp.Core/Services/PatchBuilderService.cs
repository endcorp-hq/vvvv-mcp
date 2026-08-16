using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;

namespace VvvvMcp.Core.Services;

/// <summary>
/// Builds a whole connected subgraph in ONE pass: resolves nodes (live registry
/// first, catalog fallback), adds missing NuGet dependencies, declares all pins,
/// auto-layouts by dataflow depth, wires links (including pin-group auto-indexing
/// and links into pre-existing pins), sets values, saves once, then verifies via
/// the bridge (reload + compile errors).
///
/// This replaces the old add_node × N + connect_pins × M + read_patch workflow
/// (~20 tool calls for a small scene) with a single call.
/// </summary>
public class PatchBuilderService
{
    private static readonly XNamespace PropNs = "property";

    private readonly PatchWriterService _writer;
    private readonly NodeResolutionService _resolver;
    private readonly BridgeClientService _bridge;
    private readonly ILogger<PatchBuilderService> _logger;

    public PatchBuilderService(
        PatchWriterService writer,
        NodeResolutionService resolver,
        BridgeClientService bridge,
        ILogger<PatchBuilderService> logger)
    {
        _writer = writer;
        _resolver = resolver;
        _bridge = bridge;
        _logger = logger;
    }

    // ── Spec DTOs ─────────────────────────────────────────────────────────────

    public class BuildSpec
    {
        public string FilePath { get; set; } = "";
        public List<NodeSpec> Nodes { get; set; } = new();
        public List<PadSpec> Pads { get; set; } = new();
        public List<LinkSpec> Links { get; set; } = new();
        /// <summary>After saving: touch+reload in vvvv and report compile errors.</summary>
        public bool Verify { get; set; } = true;
        /// <summary>Open/focus the document in the running vvvv editor.</summary>
        public bool Open { get; set; } = false;
        /// <summary>"compact" (ids of linked pins only) or "full" (all pin ids).</summary>
        public string Verbosity { get; set; } = "compact";
        /// <summary>
        /// When true, skip unresolvable nodes instead of aborting the whole build.
        /// The response will include a 'skippedNodes' list with the unresolved entries.
        /// Use this when some nodes might be missing (e.g. user asked for a non-existent node)
        /// so the resolvable ones still get placed.
        /// </summary>
        public bool SkipUnresolvable { get; set; } = false;
        /// <summary>
        /// When true, auto-apply correctable validation fixes (e.g. insert missing RootScene)
        /// instead of blocking with an error. The response will list what was auto-fixed in
        /// 'autoFixesApplied'. Default: true — build_patch prefers producing a working patch
        /// over returning an error that requires another round-trip.
        /// </summary>
        public bool AutoFix { get; set; } = true;
    }

    public class NodeSpec
    {
        public string Key { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Category { get; set; }
        public string? Package { get; set; }
        /// <summary>"Process" or "Operation" — normally auto-detected, override only if resolution is wrong.</summary>
        public string? Kind { get; set; }
        public string? Bounds { get; set; }
        /// <summary>Pin default values: { "Angular Speed": "0.25, 0, 0" }</summary>
        public Dictionary<string, string>? Values { get; set; }
        /// <summary>Explicit pin subset to declare. Default: all pins from the resolved description.</summary>
        public List<string>? Pins { get; set; }
    }

    public class PadSpec
    {
        public string Key { get; set; } = "";
        public string Type { get; set; } = "Float32";
        public string? Value { get; set; }
        public string? Bounds { get; set; }
        public string? Comment { get; set; }
    }

    public class LinkSpec
    {
        /// <summary>"key.Pin Name", "key" (first output) or an existing 22-char pin/pad id.</summary>
        public string From { get; set; } = "";
        /// <summary>"key.Pin Name", "key" (first input) or an existing pin id. Pin groups auto-index ("Child" → "Child 2").</summary>
        public string To { get; set; } = "";
    }

    // ── Build ─────────────────────────────────────────────────────────────────

    public async Task<object> BuildAsync(string specJson, CancellationToken ct = default)
    {
        BuildSpec spec;
        try
        {
            spec = JsonSerializer.Deserialize<BuildSpec>(specJson, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            }) ?? throw new InvalidOperationException("Empty spec");
        }
        catch (JsonException ex)
        {
            return new { success = false, error = $"Invalid spec JSON: {ex.Message}" };
        }

        if (string.IsNullOrWhiteSpace(spec.FilePath))
            return new { success = false, error = "filePath is required" };

        // ── 1. Load or create the document ───────────────────────────────────
        XDocument doc;
        var created = false;
        var savedFirst = false;  // bridge-saved an unsaved in-memory document before loading
        if (File.Exists(spec.FilePath))
        {
            doc = _writer.LoadDocument(spec.FilePath);
        }
        else
        {
            // File doesn't exist on disk yet. vvvv may already have it open as an
            // unsaved new document (the user created it in the editor but hasn't
            // pressed Ctrl+S yet). If we call CreateDocument() it generates a fresh
            // document ID that differs from vvvv's in-memory document. When we then
            // call ReloadAsync, vvvv sees an ID mismatch and silently refuses to update
            // the editor — the nodes end up in the file but are never shown.
            //
            // Fix: ask the bridge to save the in-memory document first. That writes the
            // file with vvvv's own document ID. We then load THAT file so our edits
            // carry the correct ID and ReloadAsync works normally.
            // If the bridge isn't available or vvvv doesn't have that document open,
            // the save returns a failure and we fall back to CreateDocument().
            var preSaved = false;
            if (await _bridge.CheckAvailabilityAsync())
            {
                var saveResult = await _bridge.SaveDocumentAsync(spec.FilePath);
                if (saveResult?.Success == true)
                {
                    // The save now runs synchronously on vvvv's UI thread
                    // (PostToUIThreadAndWait in the bridge). The file should exist the
                    // moment the HTTP response arrives.  Poll up to ~2 s as a belt-
                    // and-suspenders guard against OS-level write buffering.
                    for (var attempt = 0; attempt < 20 && !File.Exists(spec.FilePath); attempt++)
                        await Task.Delay(100, ct);
                    if (File.Exists(spec.FilePath))
                        preSaved = true;
                }
            }

            if (preSaved)
            {
                doc = _writer.LoadDocument(spec.FilePath);
                savedFirst = true;
            }
            else
            {
                doc = _writer.CreateDocument();
                created = true;
            }
        }

        // ── 2. Resolve all nodes (atomic: any failure aborts before writing) ──
        var resolved = new Dictionary<string, ResolvedNode>();
        var resolutionErrors = new List<object>();
        foreach (var n in spec.Nodes)
        {
            if (string.IsNullOrWhiteSpace(n.Key) || string.IsNullOrWhiteSpace(n.Name))
            {
                resolutionErrors.Add(new { node = n.Key, error = "key and name are required" });
                continue;
            }
            var r = await _resolver.ResolveAsync(n.Name, n.Category, n.Package, ct);
            if (!r.Found)
            {
                resolutionErrors.Add(new
                {
                    node = n.Key,
                    requested = n.Name,
                    category = n.Category,
                    error = "Node not found in live registry or catalog",
                    suggestions = r.Suggestions
                });
            }
            else
            {
                resolved[n.Key] = r.Node!;
            }
        }

        if (resolutionErrors.Count > 0)
        {
            // If skipUnresolvable=true, continue with the nodes that DID resolve.
            // If all nodes failed, still abort.
            if (!spec.SkipUnresolvable || resolved.Count == 0)
            {
                return new
                {
                    success = false,
                    phase = "resolve",
                    error = "Some nodes could not be resolved — nothing was written.",
                    resolutionErrors
                };
            }
            // Otherwise fall through — resolvable nodes are in `resolved`, errors in `resolutionErrors`
        }

        // ── 2b. Pre-validation (catches common mistakes before writing XML) ──
        var validator = new SpecValidator();
        var specWarnings = validator.Validate(spec, resolved);
        var autoFixesApplied = new List<object>();

        // Error-severity warnings: either auto-fix or block.
        var blockingWarnings = specWarnings.Where(w => w.Severity == "error").ToList();
        if (blockingWarnings.Count > 0)
        {
            if (spec.AutoFix)
            {
                // Auto-apply all correctable fixes
                foreach (var warning in blockingWarnings.Where(w => w.CorrectedSpec != null))
                {
                    var fix = warning.CorrectedSpec!;

                    // Add missing nodes to the spec
                    if (fix.AddNodes != null)
                    {
                        foreach (var addNode in fix.AddNodes)
                        {
                            if (spec.Nodes.All(n => !n.Key.Equals(addNode.Key, StringComparison.OrdinalIgnoreCase)))
                            {
                                spec.Nodes.Add(new NodeSpec
                                {
                                    Key = addNode.Key,
                                    Name = addNode.Name,
                                    Category = addNode.Category,
                                    Values = addNode.Values
                                });
                            }
                        }
                    }

                    // Replace links
                    if (fix.ReplaceLinks != null)
                    {
                        foreach (var linkFix in fix.ReplaceLinks)
                        {
                            if (!string.IsNullOrEmpty(linkFix.OldFrom))
                            {
                                // Remove the old link
                                spec.Links.RemoveAll(l =>
                                    l.From.Equals(linkFix.OldFrom, StringComparison.OrdinalIgnoreCase) &&
                                    l.To.Equals(linkFix.OldTo, StringComparison.OrdinalIgnoreCase));
                            }
                            // Add the new link
                            spec.Links.Add(new LinkSpec { From = linkFix.NewFrom, To = linkFix.NewTo });
                        }
                    }

                    // Remove nodes
                    if (fix.RemoveNodeKeys != null)
                    {
                        foreach (var key in fix.RemoveNodeKeys)
                            spec.Nodes.RemoveAll(n => n.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
                    }

                    autoFixesApplied.Add(new
                    {
                        rule = warning.RuleId,
                        message = warning.Message,
                        applied = warning.Fix
                    });
                }

                // Re-resolve newly added nodes
                foreach (var n in spec.Nodes.Where(n => !resolved.ContainsKey(n.Key)))
                {
                    var r = await _resolver.ResolveAsync(n.Name, n.Category, n.Package);
                    if (r.Node != null)
                        resolved[n.Key] = r.Node;
                }

                // Check if any blocking warnings had NO correctedSpec (unfixable)
                var unfixable = blockingWarnings.Where(w => w.CorrectedSpec == null).ToList();
                if (unfixable.Count > 0)
                {
                    return new
                    {
                        success = false,
                        phase = "pre-validation",
                        error = "Spec has issues that cannot be auto-fixed. Address these manually.",
                        autoFixesApplied = autoFixesApplied.Count > 0 ? autoFixesApplied : null,
                        validationErrors = unfixable.Select(w => new
                        {
                            rule = w.RuleId,
                            severity = w.Severity,
                            message = w.Message,
                            fix = w.Fix
                        }).ToList()
                    };
                }
            }
            else
            {
                // AutoFix disabled — block with error details + corrected spec
                return new
                {
                    success = false,
                    phase = "pre-validation",
                    error = "Spec has structural issues that would produce a broken patch. Fix these before building.",
                    validationErrors = blockingWarnings.Select(w => new
                    {
                        rule = w.RuleId,
                        severity = w.Severity,
                        message = w.Message,
                        fix = w.Fix,
                        correctedSpec = w.CorrectedSpec != null ? new
                        {
                            addNodes = w.CorrectedSpec.AddNodes?.Select(n => new
                            {
                                key = n.Key,
                                name = n.Name,
                                category = n.Category,
                                values = n.Values
                            }).ToList(),
                            replaceLinks = w.CorrectedSpec.ReplaceLinks?
                                .Where(r => !string.IsNullOrEmpty(r.OldFrom))
                                .Select(r => new
                                {
                                    remove = new { from = r.OldFrom, to = r.OldTo },
                                    add = new { from = r.NewFrom, to = r.NewTo }
                                }).ToList(),
                            addLinks = w.CorrectedSpec.ReplaceLinks?
                                .Where(r => string.IsNullOrEmpty(r.OldFrom))
                                .Select(r => new { from = r.NewFrom, to = r.NewTo })
                                .ToList(),
                            removeNodeKeys = w.CorrectedSpec.RemoveNodeKeys
                        } : (object?)null
                    }).ToList(),
                    validationWarnings = specWarnings.Where(w => w.Severity != "error").Select(w => new
                    {
                        rule = w.RuleId,
                        severity = w.Severity,
                        message = w.Message,
                        fix = w.Fix
                    }).ToList()
                };
            }
        }

        // ── 3. Dependencies ──────────────────────────────────────────────────
        var depsAdded = new List<string>();
        foreach (var pkg in resolved.Values.Select(r => r.Package).Where(p => p.Length > 0).Distinct())
        {
            if (!HasDependency(doc, pkg))
            {
                _writer.AddDependency(doc, pkg);
                depsAdded.Add(pkg);
            }
        }

        // Warn about packages that are referenced but not installed/loaded in vvvv
        // (nodes resolved from the offline catalog may come from packs vvvv doesn't have).
        var depsNotLoaded = new List<string>();
        if (depsAdded.Count > 0 && await _bridge.CheckAvailabilityAsync())
        {
            var loaded = await _bridge.GetPackagesAsync();
            if (loaded is not null)
            {
                var loadedIds = loaded.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var pkg in depsAdded.Where(p => !loadedIds.Contains(p)))
                    depsNotLoaded.Add(pkg);
            }
        }

        // ── 4. Layout ────────────────────────────────────────────────────────
        var bounds = ComputeLayout(spec, resolved);

        // ── 5. Emit nodes ────────────────────────────────────────────────────
        var nodeIds = new Dictionary<string, string>();
        var pinIds = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var pinKinds = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase); // pinName -> InputPin/OutputPin
        var optionalPinElements = new Dictionary<string, (XElement El, bool HasValue)>(); // pinId -> element (for post-link hiding)

        foreach (var n in spec.Nodes)
        {
            var r = resolved[n.Key];
            var kind = n.Kind is not null
                ? (n.Kind.Equals("Process", StringComparison.OrdinalIgnoreCase) ? "ProcessAppFlag" : "OperationCallFlag")
                : r.XmlNodeKind;

            // Pins to declare: explicit subset or all from description.
            // NOTE: pin-group base pins (e.g. "Child" on RootScene) carry Visibility=Hidden
            // in the symbol data, but their group INSTANCES are visible by default in vvvv —
            // never hide pin-group pins.
            var pinsToDeclare = new List<(string Name, string Kind, bool Optional, bool StateOut)>();
            string HideAware(Models.NodePin p, string kind) =>
                p.IsHidden && !p.IsPinGroup ? kind + ":hidden" : kind;
            if (n.Pins is { Count: > 0 })
            {
                foreach (var p in n.Pins)
                {
                    var inDesc = r.Inputs.FirstOrDefault(d => d.Name.Equals(p, StringComparison.OrdinalIgnoreCase));
                    var outDesc = r.Outputs.FirstOrDefault(d => d.Name.Equals(p, StringComparison.OrdinalIgnoreCase));
                    pinsToDeclare.Add((inDesc?.Name ?? outDesc?.Name ?? p,
                        inDesc is not null ? HideAware(inDesc, "InputPin") : HideAware(outDesc!, "OutputPin"),
                        (inDesc?.IsOptional ?? outDesc?.IsOptional ?? false) && !(inDesc?.IsPinGroup ?? outDesc?.IsPinGroup ?? false),
                        outDesc is not null && IsStateOutput(outDesc, r)));
                }
            }
            else
            {
                if (kind == "ProcessAppFlag")
                    pinsToDeclare.Add(("Node Context", "InputPin:hidden", false, false));
                // Declare all pins; hidden-by-default ones get IsHidden so the
                // patch looks exactly like a hand-placed node in vvvv.
                pinsToDeclare.AddRange(r.Inputs.Select(p => (p.Name, HideAware(p, "InputPin"), p.IsOptional && !p.IsPinGroup, false)));
                pinsToDeclare.AddRange(r.Outputs.Select(p => (p.Name, HideAware(p, "OutputPin"), p.IsOptional && !p.IsPinGroup, IsStateOutput(p, r))));
            }

            var nodeId = VlIdGenerator.NewId();
            var pinIdMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var pinKindMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            var nodeRef = new XElement(PropNs + "NodeReference",
                new XAttribute("LastCategoryFullName", r.Category),
                new XAttribute("LastDependency", r.DependencyFile),
                new XElement("Choice",
                    new XAttribute("Kind", "NodeFlag"),
                    new XAttribute("Name", "Node"),
                    new XAttribute("Fixed", "true")),
                new XElement("Choice",
                    new XAttribute("Kind", kind),
                    new XAttribute("Name", r.Name)));

            var nodeEl = new XElement("Node",
                new XAttribute("Bounds", bounds[n.Key]),
                new XAttribute("Id", nodeId),
                nodeRef);

            foreach (var (pinName, pinKindRaw, optional, stateOut) in pinsToDeclare)
            {
                var hidden = pinKindRaw.EndsWith(":hidden");
                var pinKind = hidden ? pinKindRaw[..^7] : pinKindRaw;
                var pinId = VlIdGenerator.NewId();
                pinIdMap[pinName] = pinId;
                pinKindMap[pinName] = pinKind;

                var pinEl = new XElement("Pin",
                    new XAttribute("Id", pinId),
                    new XAttribute("Name", pinName),
                    new XAttribute("Kind", pinKind));
                if (hidden)
                    pinEl.Add(new XAttribute("IsHidden", "true"));

                // Pin default values — skip values that equal the VL type-system default.
                // Writing an explicit DefaultValue that matches the type default causes vvvv
                // to render the pin enlarged (indicating user customisation) even though no
                // meaningful change was made. Only persist genuinely non-default values.
                string? pinValue = null;
                var hasValue = n.Values is not null && n.Values.TryGetValue(pinName, out pinValue);
                if (hasValue && pinValue is not null)
                {
                    // Look up the pin's declared type from the resolved description.
                    var pinType = r.Inputs
                        .FirstOrDefault(d => d.Name.Equals(pinName, StringComparison.OrdinalIgnoreCase))?.Type
                        ?? r.Outputs
                        .FirstOrDefault(d => d.Name.Equals(pinName, StringComparison.OrdinalIgnoreCase))?.Type;
                    if (!IsTypeDefault(pinType, pinValue))
                        pinEl.Add(new XAttribute("DefaultValue", pinValue));
                    else
                        hasValue = false; // treat as no value: optional unlinked pins still get hidden
                }

                // Track optional + state-output pins: vvvv hides them when unlinked
                if ((optional || stateOut) && !hidden)
                    optionalPinElements[pinId] = (pinEl, hasValue);

                nodeEl.Add(pinEl);
            }

            GetMainCanvas(doc).Add(nodeEl);
            nodeIds[n.Key] = nodeId;
            pinIds[n.Key] = pinIdMap;
            pinKinds[n.Key] = pinKindMap;
        }

        // ── 6. Emit pads ─────────────────────────────────────────────────────
        var padIds = new Dictionary<string, string>();
        foreach (var p in spec.Pads)
        {
            var padId = VlIdGenerator.NewId();
            var (typeCat, typeDep) = TypeCategoryFor(p.Type);
            var padEl = new XElement("Pad",
                new XAttribute("Id", padId),
                new XAttribute("Comment", p.Comment ?? ""),
                new XAttribute("Bounds", bounds.TryGetValue(p.Key, out var pb) ? pb : "300,100,35,15"),
                new XAttribute("ShowValueBox", "true"),
                new XAttribute("isIOBox", "true"),
                new XElement(PropNs + "TypeAnnotation",
                    new XAttribute("LastCategoryFullName", typeCat),
                    new XAttribute("LastDependency", typeDep),
                    new XElement("Choice",
                        new XAttribute("Kind", "TypeFlag"),
                        new XAttribute("Name", p.Type))));
            if (p.Value is not null)
                padEl.Add(new XAttribute("Value", p.Value));

            GetMainCanvas(doc).Add(padEl);
            padIds[p.Key] = padId;
        }

        // ── 7. Links ─────────────────────────────────────────────────────────
        var appPatch = GetApplicationPatch(doc);
        var linksCreated = 0;
        var linkErrors = new List<object>();
        var usedTargetPins = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var pendingGroupPins = new List<(string NodeId, string PinName, string PinId)>();
        var linkedPinIds = new HashSet<string>();

        foreach (var link in spec.Links)
        {
            var fromId = ResolveEndpoint(link.From, isSource: true, nodeIds, padIds, pinIds, pinKinds, resolved, usedTargetPins, pendingGroupPins, doc, out var fromErr);
            var toId = ResolveEndpoint(link.To, isSource: false, nodeIds, padIds, pinIds, pinKinds, resolved, usedTargetPins, pendingGroupPins, doc, out var toErr);

            if (fromId is null || toId is null)
            {
                linkErrors.Add(new
                {
                    link = $"{link.From} -> {link.To}",
                    error = fromErr ?? toErr
                });
                continue;
            }

            // Guard: remove any pre-existing link whose target equals this input pin.
            // vvvv input pins accept only one incoming connection. The XML parser tolerates
            // duplicates but the runtime evaluates only the last one — remove stale links
            // first so re-patching an existing canvas stays clean.
            RemoveExistingLinksToPin(appPatch, toId);

            appPatch.Add(new XElement("Link",
                new XAttribute("Id", VlIdGenerator.NewId()),
                new XAttribute("Ids", $"{fromId},{toId}")));
            linksCreated++;
            linkedPinIds.Add(fromId);
            linkedPinIds.Add(toId);
        }

        // Pin-group instances allocated during link resolution ("Child 2", …)
        // need their Pin elements emitted before saving.
        foreach (var (nodeId, pinName, pinId) in pendingGroupPins)
        {
            var nodeEl = doc.Root!.Descendants("Node")
                .FirstOrDefault(n => n.Attribute("Id")?.Value == nodeId);
            nodeEl?.Add(new XElement("Pin",
                new XAttribute("Id", pinId),
                new XAttribute("Name", pinName),
                new XAttribute("Kind", "InputPin")));
        }

        // vvvv hides optional pins that are neither linked nor assigned a value
        foreach (var (pinId, (el, hasValue)) in optionalPinElements)
        {
            if (!hasValue && !linkedPinIds.Contains(pinId))
                el.Add(new XAttribute("IsHidden", "true"));
        }

        // ── 8. Full-canvas relayout then save ────────────────────────────────
        // Recompute positions for every node in the canvas using the complete
        // graph (existing + newly added). This fixes multi-call scenarios where
        // depth was 0 for sinks placed in earlier calls without links.
        RelayoutFullCanvas(doc);

        _writer.SaveDocument(doc, spec.FilePath);

        // ── 9. Verify via bridge ─────────────────────────────────────────────
        object? verification = null;
        var bridgeUp = await _bridge.CheckAvailabilityAsync();
        if (bridgeUp)
        {
            // Touch so vvvv's file watcher definitely notices
            try { File.SetLastWriteTimeUtc(spec.FilePath, DateTime.UtcNow); } catch { }

            if (spec.Verify || spec.Open)
            {
                // Compile errors only exist for documents loaded in the session —
                // load (and show) the document, then poll until its compilation settles.
                await _bridge.OpenDocumentAsync(spec.FilePath);
                await _bridge.ReloadFileAsync(spec.FilePath);
            }

            if (spec.Verify)
            {
                var docId = doc.Root?.Attribute("Id")?.Value;
                List<BridgeErrorInfo>? errors = null;
                var lastCount = -1;
                var stableRounds = 0;

                // Poll up to ~8s; compilation of a freshly opened doc takes 1-3s.
                for (var i = 0; i < 16; i++)
                {
                    await Task.Delay(500, ct);
                    errors = await _bridge.GetErrorsAsync();
                    var count = FilterDocErrors(errors, docId).Count();
                    if (count == lastCount) stableRounds++; else stableRounds = 0;
                    lastCount = count;
                    if (stableRounds >= 2 && i >= 3) break; // stable result
                }

                if (errors is not null)
                {
                    var errs = FilterDocErrors(errors, docId)
                        // Report ALL severity levels (Error, Warning, etc.).
                        // Type-mismatch issues in vvvv can arrive as non-Error severity;
                        // filtering to Error-only causes them to be silently dropped.
                        .Take(10)
                        .Select(e => new
                        {
                            e.Severity,
                            e.Message,
                            e.Why,
                            e.ElementId,
                            e.Source,
                            nodeKey = nodeIds.FirstOrDefault(kv => kv.Value.Equals(e.ElementId, StringComparison.OrdinalIgnoreCase)).Key
                                 ?? pinIds.SelectMany(kv => kv.Value)
                                      .FirstOrDefault(p => p.Value.Equals(e.ElementId, StringComparison.OrdinalIgnoreCase)).Key
                        })
                        .ToList();
                    var errorCount = errs.Count(e => e.Severity?.Contains("Error", StringComparison.OrdinalIgnoreCase) ?? true);
                    verification = new
                    {
                        compileErrors = errorCount,
                        messages = errs,
                        hint = errorCount > 0
                            ? "Fix the spec and re-run build_patch — it is safe to re-run on the same file (remove broken nodes first with remove_node if needed)."
                            : errs.Count > 0 ? "Warnings present but no compile errors." : "No compile errors."
                    };
                }
            }
        }

        // ── 10. Compact result ───────────────────────────────────────────────
        var full = spec.VerosityFull();
        return new
        {
            success = linkErrors.Count == 0,
            created,
            savedFirst = savedFirst ? true : (bool?)null,
            filePath = spec.FilePath,
            nodes = spec.Nodes
                .Where(n => resolved.ContainsKey(n.Key))  // only resolved nodes
                .Select(n =>
                {
                    var r = resolved[n.Key];
                    var result = new Dictionary<string, object?>
                    {
                        ["key"] = n.Key,
                        ["id"] = nodeIds[n.Key],
                        ["node"] = r.FullName,
                        ["kind"] = r.Kind,
                        ["origin"] = r.Origin
                    };
                    if (full)
                        result["pins"] = pinIds[n.Key];
                    else
                        result["pins"] = pinIds[n.Key]
                            .Where(kv => linkedPinIds.Contains(kv.Value))
                            .ToDictionary(kv => kv.Key, kv => kv.Value);
                    return result;
                }).ToList(),
            skippedNodes = resolutionErrors.Count > 0 ? resolutionErrors : null,
            pads = padIds.Select(kv => new { key = kv.Key, id = kv.Value }).ToList(),
            linksCreated,
            linkErrors = linkErrors.Count > 0 ? linkErrors : null,
            dependenciesAdded = depsAdded.Count > 0 ? depsAdded : null,
            dependenciesNotLoaded = depsNotLoaded.Count > 0 ? depsNotLoaded : null,
            dependenciesNotLoadedHint = depsNotLoaded.Count > 0
                ? "These packages are not loaded in the running vvvv. Install via: nuget install <id> (or Document > Dependencies in vvvv, which offers to install missing ones)."
                : null,
            bridge = bridgeUp ? "connected" : "offline (no verify/reload)",
            verification,
            autoFixesApplied = autoFixesApplied.Count > 0 ? autoFixesApplied : null,
            validationWarnings = specWarnings.Where(w => w.Severity != "error").Any()
                ? specWarnings.Where(w => w.Severity != "error").Select(w => new
                {
                    rule = w.RuleId,
                    severity = w.Severity,
                    message = w.Message,
                    fix = w.Fix
                }).ToList()
                : null,
            existingContent = !created ? SummarizeExistingContent(doc, spec) : null,
            hint = "To wire this subgraph to existing nodes: run build_patch again with only links (nodes: []), referencing these pin ids and the existing pin ids from read_patch."
        };
    }

    /// <summary>
    /// When build_patch is called on an existing file, summarizes what's already in the patch
    /// so the LLM has awareness of user-created content. This enables co-patching: the LLM
    /// sees what nodes/links the user may have added and avoids blindly overwriting them.
    /// Returns null if the patch only contains nodes from this build_patch call.
    /// </summary>
    private static object? SummarizeExistingContent(XDocument doc, BuildSpec spec)
    {
        var canvas = doc.Root?
            .Element("Patch")?
            .Element("Canvas") ??
            doc.Root?.Element("Patch")?.Elements()
                .FirstOrDefault(e => e.Name.LocalName == "Canvas" || e.Attribute("Id") != null);

        if (canvas == null) return null;

        // Count existing nodes NOT created by this build_patch call
        var newNodeIds = new HashSet<string>(); // we don't have IDs yet at this point, so use name heuristic
        var existingNodes = canvas.Elements("Node")
            .Select(n => new
            {
                Id = n.Attribute("Id")?.Value,
                Name = n.Attribute("Name")?.Value ?? "",
                Category = n.Attribute("Category")?.Value ?? ""
            })
            .ToList();

        // Filter to nodes that were already there before this call
        // (All nodes in the file are "existing" since we haven't written new ones yet at the point we call this)
        var existingLinks = canvas.Elements("Link").Count();

        if (existingNodes.Count == 0) return null;

        return new
        {
            nodeCount = existingNodes.Count,
            linkCount = existingLinks,
            nodes = existingNodes.Take(20).Select(n => $"{n.Name} [{n.Category}]").ToList(),
            note = existingNodes.Count > 20
                ? $"...and {existingNodes.Count - 20} more. Use read_patch for full details."
                : "Use read_patch to get full node IDs and pin IDs for wiring into existing content."
        };
    }

    /// <summary>
    /// State outputs (the process/class instance itself) are hidden by default in vvvv —
    /// you only show them when operating on the instance. Detected via the IsState flag
    /// from the live symbols, or by name/type heuristics for factory-sourced nodes.
    /// </summary>
    private static bool IsStateOutput(Models.NodePin outputPin, ResolvedNode node)
    {
        if (outputPin.IsState) return true;
        if (outputPin.Name.Equals("State Output", StringComparison.OrdinalIgnoreCase)) return true;
        // Output pin whose type is the node's own type (e.g. "Output: Box" on Box)
        var nodeBaseName = node.Name;
        var paren = nodeBaseName.IndexOf(" (", StringComparison.Ordinal);
        if (paren > 0) nodeBaseName = nodeBaseName[..paren];
        if (outputPin.Type.Equals(nodeBaseName, StringComparison.OrdinalIgnoreCase)
            && node.Kind == "Process")
            return true;
        return false;
    }

    /// <summary>
    /// Errors belonging to a document (by Document Id).
    /// If the session only has errors for OTHER documents (none for ours) we include all
    /// errors — this surfaces type-mismatch messages that vvvv attributes to a dependency
    /// document rather than the patch that actually contains the bad link.
    /// Errors with no DocumentId are always included.
    /// </summary>
    private static IEnumerable<BridgeErrorInfo> FilterDocErrors(List<BridgeErrorInfo>? errors, string? docId)
    {
        if (errors is null) return Enumerable.Empty<BridgeErrorInfo>();
        // No doc-id filtering possible or no errors have ids at all → return everything.
        if (string.IsNullOrEmpty(docId) || !errors.Any(e => e.DocumentId is not null))
            return errors;

        var ourErrors = errors.Where(e =>
            e.DocumentId is null ||
            e.DocumentId.Equals(docId, StringComparison.OrdinalIgnoreCase)).ToList();

        // If there are errors but none map to our document, return all errors —
        // vvvv sometimes attributes link/type errors to the library document that
        // defines the node types rather than the patch with the bad connection.
        return ourErrors.Count > 0 ? ourErrors : errors;
    }

    /// <summary>
    /// Returns true when <paramref name="value"/> equals the VL type-system default for
    /// <paramref name="pinType"/>.  Writing an explicit DefaultValue that is equal to the
    /// type default causes vvvv to render the pin enlarged (indicating user customisation)
    /// even though no meaningful override was made.  Skip those to keep the patch clean.
    /// </summary>
    private static bool IsTypeDefault(string? pinType, string value)
    {
        if (string.IsNullOrEmpty(pinType)) return false;
        var v = value.Trim();
        return pinType switch
        {
            // Numeric types: type default is always 0 regardless of which node the pin is on.
            "Float32" or "Single" => v is "0" or "0.0" or "0.00",
            "Float64" or "Double" => v is "0" or "0.0" or "0.00",
            "Integer32" or "Int32" => v is "0",
            "Integer64" or "Int64" => v is "0",
            // Vector types: type default is the zero vector.
            "Vector2" => v is "0, 0" or "0,0",
            "Vector3" => v is "0, 0, 0" or "0,0,0",
            "Vector4" => v is "0, 0, 0, 0" or "0,0,0,0",
            // Strings: empty string.
            "String" => v is "",
            // Boolean is intentionally excluded: pin-level defaults are node-specific
            // (e.g. Enabled=true, Clear=true, Is Shadow Caster=true).  The VL type
            // system default for Boolean IS false, but almost all boolean pins that
            // matter in practice default to true.  Guessing wrong here would silently
            // suppress intentional overrides, so we never filter Boolean values.
            // For any other type an empty string means "no override"; never suppress
            // explicitly set non-empty values for types we don't recognise.
            _ => v is ""
        };
    }

    /// <summary>
    /// Removes any existing <c>&lt;Link&gt;</c> elements inside <paramref name="appPatch"/>
    /// whose second pin ID (the target input) equals <paramref name="targetPinId"/>.
    /// vvvv input pins accept only one incoming connection; the XML parser tolerates
    /// duplicates but the runtime evaluates only the last one, causing confusing behaviour.
    /// Pre-emptively clean up stale links when re-patching an existing canvas.
    /// </summary>
    private static void RemoveExistingLinksToPin(XElement appPatch, string targetPinId)
    {
        var stale = appPatch.Elements("Link")
            .Where(l =>
            {
                var ids = l.Attribute("Ids")?.Value?.Split(',');
                return ids is { Length: >= 2 } && ids[1].Trim() == targetPinId;
            })
            .ToList();
        foreach (var l in stale)
            l.Remove();
    }

    // ── Endpoint resolution ───────────────────────────────────────────────────

    private string? ResolveEndpoint(
        string endpoint, bool isSource,
        Dictionary<string, string> nodeIds,
        Dictionary<string, string> padIds,
        Dictionary<string, Dictionary<string, string>> pinIds,
        Dictionary<string, Dictionary<string, string>> pinKinds,
        Dictionary<string, ResolvedNode> resolved,
        Dictionary<string, HashSet<string>> usedTargetPins,
        List<(string NodeId, string PinName, string PinId)> pendingGroupPins,
        XDocument doc,
        out string? error)
    {
        error = null;
        endpoint = endpoint.Trim();

        var dot = endpoint.IndexOf('.');
        var key = dot < 0 ? endpoint : endpoint[..dot];
        var pinName = dot < 0 ? null : endpoint[(dot + 1)..];

        // Pad as source
        if (padIds.TryGetValue(key, out var padId))
        {
            if (!isSource) { error = $"Pad '{key}' cannot be a link target (use a node input pin)"; return null; }
            return padId;
        }

        if (!nodeIds.TryGetValue(key, out var nodeId))
        {
            // Not a spec key — two fallbacks:
            // 1. Raw 22-char pin/pad id with no dot (from read_patch output) → use as-is.
            // 2. nodeId.PinName format where the node is already in the document (follow-up
            //    build_patch calls that reference nodes from a previous call by their XML Id).
            if (dot < 0 && endpoint.Length >= 15)
                return endpoint;

            if (dot > 0 && key.Length >= 15)
            {
                // Look up the node in the existing document and find the pin by name
                var existingNode = doc.Root!.Descendants("Node")
                    .FirstOrDefault(n => n.Attribute("Id")?.Value == key);
                if (existingNode is not null)
                {
                    var pin = existingNode.Elements("Pin")
                        .FirstOrDefault(p => p.Attribute("Name")?.Value?.Equals(pinName, StringComparison.OrdinalIgnoreCase) == true);
                    if (pin is not null)
                        return pin.Attribute("Id")?.Value;
                    // List available pins to help the caller
                    var existingPins = existingNode.Elements("Pin")
                        .Select(p => p.Attribute("Name")?.Value)
                        .Where(n => n is not null)
                        .ToList();
                    error = $"Pin '{pinName}' not found on existing node '{key}'. Available: {string.Join(", ", existingPins)}";
                    return null;
                }
            }

            error = $"'{key}' is neither a node/pad key from this spec nor a known pin id";
            return null;
        }

        var pins = pinIds[key];
        var kinds = pinKinds[key];

        // No pin specified: first output (source) or first input (target)
        if (pinName is null)
        {
            var wanted = isSource ? "OutputPin" : "InputPin";
            var candidate = pins.Keys.FirstOrDefault(p =>
                kinds.TryGetValue(p, out var k) && k == wanted &&
                !p.Equals("Node Context", StringComparison.OrdinalIgnoreCase));
            if (candidate is null)
            {
                error = $"Node '{key}' has no {(isSource ? "output" : "input")} pins";
                return null;
            }
            if (!isSource) MarkUsed(nodeId, candidate);
            return pins[candidate];
        }

        // Exact pin
        if (pins.TryGetValue(pinName, out var exactId))
        {
            if (isSource)
                return exactId; // outputs can feed any number of links

            // Target already wired → pin-group auto-indexing: "Child" → "Child 2" → …
            if (usedTargetPins.TryGetValue(nodeId, out var used) && used.Contains(pinName))
            {
                var idx = 2;
                string candidate;
                while (used.Contains(candidate = $"{pinName} {idx}")) idx++;
                return AllocateGroupPin(nodeId, candidate, pins, kinds);
            }
            MarkUsed(nodeId, pinName);
            return exactId;
        }

        // Unknown pin name — maybe a pin-group instance not yet declared ("Child 2")
        if (!isSource && resolved.TryGetValue(key, out var r) &&
            r.Inputs.Any(p => pinName.StartsWith(p.Name + " ", StringComparison.OrdinalIgnoreCase) ||
                              p.Name.Equals(pinName, StringComparison.OrdinalIgnoreCase)))
        {
            return AllocateGroupPin(nodeId, pinName, pins, kinds);
        }

        // Suggest available pins
        var available = string.Join(", ", pins.Keys.Where(p => !p.Equals("Node Context", StringComparison.OrdinalIgnoreCase)));
        error = $"Pin '{pinName}' not found on '{key}'. Available: {available}";
        return null;

        void MarkUsed(string nid, string pn)
        {
            if (!usedTargetPins.TryGetValue(nid, out var set))
                usedTargetPins[nid] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            set.Add(pn);
        }

        string AllocateGroupPin(string nid, string newPinName,
            Dictionary<string, string> pins, Dictionary<string, string> kinds)
        {
            var pinId = VlIdGenerator.NewId();
            pins[newPinName] = pinId;
            kinds[newPinName] = "InputPin";
            MarkUsed(nid, newPinName);
            pendingGroupPins.Add((nid, newPinName, pinId));
            return pinId;
        }
    }

    // ── Layout ────────────────────────────────────────────────────────────────

    private Dictionary<string, string> ComputeLayout(BuildSpec spec, Dictionary<string, ResolvedNode> resolved)
    {
        var result = new Dictionary<string, string>();
        var explicitBounds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var n in spec.Nodes.Where(n => n.Bounds is not null))
        {
            result[n.Key] = n.Bounds!;
            explicitBounds.Add(n.Key);
        }
        foreach (var p in spec.Pads.Where(p => p.Bounds is not null))
        {
            result[p.Key] = p.Bounds!;
            explicitBounds.Add(p.Key);
        }

        // Topological depth per key (longest path from a source)
        var keys = spec.Nodes.Select(n => n.Key).Concat(spec.Pads.Select(p => p.Key)).ToHashSet();
        var depth = keys.ToDictionary(k => k, _ => 0);
        for (int i = 0; i < keys.Count; i++)
        {
            foreach (var l in spec.Links)
            {
                var from = l.From.Split('.')[0];
                var to = l.To.Split('.')[0];
                if (keys.Contains(from) && keys.Contains(to) && depth[to] < depth[from] + 1)
                    depth[to] = depth[from] + 1;
            }
        }

        // Pre-compute which pins are linked per spec key so the sizing functions
        // apply the same optional-pin hiding logic as the pin-writing step.
        // Endpoints that are raw 22-char VL IDs (wiring into existing patches) are skipped.
        var linkedPinsPerKey = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var link in spec.Links)
        {
            void TrackLinked(string endpoint)
            {
                var dot = endpoint.IndexOf('.');
                if (dot <= 0 || dot >= endpoint.Length - 1) return;
                var k = endpoint[..dot];
                if (k.Length == 22) return; // raw existing-patch pin ID, not a spec key
                var pin = endpoint[(dot + 1)..];
                if (!linkedPinsPerKey.TryGetValue(k, out var s))
                    linkedPinsPerKey[k] = s = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                s.Add(pin);
            }
            TrackLinked(link.From);
            TrackLinked(link.To);
        }

        // Index explicit pin values per key: a pin with a value stays visible even when
        // optional and unlinked (vvvv only hides optional pins that have no value AND no link).
        var valuesPerKey = spec.Nodes
            .Where(n => n.Values is { Count: > 0 })
            .ToDictionary(n => n.Key, n => n.Values!, StringComparer.OrdinalIgnoreCase);

        // A pin is "effectively visible" in the rendered node iff:
        //   1. Not statically hidden in the registry
        //   2. Not a state output (hidden by default — only show when operating on the instance)
        //   3. Not an optional-unlinked-without-value pin (vvvv auto-hides these post-link)
        //   4. [Heuristic] "SetXxx" toggle pins (SetTransformation, SetMaterial, …) are always
        //      hidden in freshly placed vvvv nodes — they only need wiring when doing manual
        //      update triggers. Same for "New Xxx" setter pins (e.g. "New Clock" on LFO).
        //      This heuristic fires when IsOptional isn't yet populated by the live registry.
        // This mirrors the post-link hide pass in BuildAsync so VisualHeightOf/WidthOf
        // produce estimates that match what vvvv actually renders.
        bool IsPinEffectivelyVisible(Models.NodePin p, ResolvedNode r,
            HashSet<string>? linked, Dictionary<string, string>? values)
        {
            if (p.IsHidden) return false;
            if (IsStateOutput(p, r)) return false;
            if (p.IsOptional && !p.IsPinGroup)
            {
                var isLinked  = linked?.Contains(p.Name) ?? false;
                var hasValue  = values?.ContainsKey(p.Name) ?? false;
                if (!isLinked && !hasValue) return false;
            }
            // "SetXxx" update-trigger pins: always hidden until explicitly wired.
            // "New Xxx" replacement-setter pins: same pattern (e.g. "New Clock" on LFO).
            if (!p.IsPinGroup && !(linked?.Contains(p.Name) ?? false) && !(values?.ContainsKey(p.Name) ?? false))
            {
                if (p.Name.Length > 3
                    && p.Name.StartsWith("Set", StringComparison.OrdinalIgnoreCase)
                    && char.IsUpper(p.Name[3]))
                    return false;
                if (p.Name.Length > 4
                    && p.Name.StartsWith("New ", StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }

        // Returns true when the node shows a two-line header (name + type subtitle).
        // This happens for record/class-method operations that carry an explicit state
        // instance pin (state=true on any input or output).
        bool HasTwoLineHeader(ResolvedNode r) =>
            r.Inputs.Any(p => p.IsState) || r.Outputs.Any(p => p.IsState);

        // vvvv node Bounds: height is 19 for single-line nodes, 26 for two-line
        // (record/class method nodes that show the type name as a subtitle below the op name).
        // VisualHeightOf is also used as the per-row height when computing layout Y positions.
        int VisualHeightOf(string key)
        {
            if (!resolved.TryGetValue(key, out var r)) return 15; // pads
            return NodeSizer.NodeHeight(HasTwoLineHeader(r));
        }

        // Node width = max(pin_width, text_width + padding)
        //   pin_width  = 5 + 20*(n−1)  where n = max(1, max(effIn, effOut))
        //   text_width = Lucida Sans Unicode measured via GDI+, calibrated to vvvv canvas units
        //   padding    = 12px (6px each side)
        // Two-line nodes also include the subtitle (last segment of category) in the max().
        // Reference data (all exact from real patches):
        //   + → 25,  Cons → 39,  LFO → 45,  RGBA(Join) → 65,  SwitchOutput → 77
        //   Split(ADSRSettings) → 225,  Split(BezierSegment) → 69,  Create(BezierKnot) → 55
        int WidthOf(string key)
        {
            if (!resolved.TryGetValue(key, out var r)) return 35; // pads

            linkedPinsPerKey.TryGetValue(key, out var linked);
            valuesPerKey.TryGetValue(key, out var values);
            var effIn  = r.Inputs.Count(p => IsPinEffectivelyVisible(p, r, linked, values));
            var effOut = r.Outputs.Count(p => IsPinEffectivelyVisible(p, r, linked, values));

            // Strip variant suffix " (Foo)" — vvvv renders "Damper (3D)" as "Damper" with
            // the variant in a smaller secondary annotation; only the primary name drives width.
            var displayName = r.Name;
            var parenIdx = displayName.IndexOf(" (", StringComparison.Ordinal);
            if (parenIdx > 0) displayName = displayName[..parenIdx];

            // Subtitle text for two-line nodes: last dot-segment of category
            // e.g. "Math.BezierSegment" → subtitle "BezierSegment"
            string? subtitle = null;
            if (HasTwoLineHeader(r))
            {
                var dotIdx = r.Category.LastIndexOf('.');
                if (dotIdx >= 0) subtitle = r.Category[(dotIdx + 1)..];
            }

            return NodeSizer.NodeWidth(effIn, effOut, displayName, subtitle);
        }

        // ── Y positions: rows by topological depth, top=sources, bottom=sinks ──
        // GapY = gap between the bottom edge of one row and the top edge of the next.
        const int GapY   = 20;
        const int StartY = 40;

        var maxDepth = keys.Count > 0 ? keys.Max(k => depth[k]) : 0;
        var rowY = new int[maxDepth + 1];
        {
            int y = StartY;
            for (int d = 0; d <= maxDepth; d++)
            {
                rowY[d] = y;
                var rowHeight = keys.Where(k => depth[k] == d && !explicitBounds.Contains(k))
                    .Select(VisualHeightOf).DefaultIfEmpty(19).Max();
                y += rowHeight + GapY;
            }
        }

        // ── X positions: bottom-up placement with pin-aware preferred positioning ──
        // Process from deepest layer (sinks) to shallowest (sources).
        // For each node P that feeds target node N at N's i-th visible input pin:
        //   preferred center X of P  =  N.left + 5 + 20*i
        //   (pins are evenly spaced: first at +5, subsequent at +20 each)
        // Nodes within a layer are sorted by preferred center X so that predecessors
        // feeding earlier (leftward) pins of the same node come first.
        const int ColGap = 20;   // horizontal gap between adjacent nodes in the same layer
        const int StartX = 43;   // left-most X coordinate (matches vvvv's default canvas origin)

        // Pre-compute widths (pads use type-specific defaults)
        var padSpecByKey = spec.Pads.ToDictionary(p => p.Key, p => p, StringComparer.OrdinalIgnoreCase);
        int PadWidth(string key) => padSpecByKey.TryGetValue(key, out var ps) ? ps.Type switch
        {
            "Boolean" => 35,
            "String" => 150,
            "Vector2" => 65,
            "Vector3" => 85,
            "Vector4" => 105,
            "RGBA" or "RGB" or "HSV" or "HSL" => 65,
            "Matrix" => 85,
            _ => 35  // Float32, Integer32, etc.
        } : 35;
        int PadHeight(string key) => padSpecByKey.TryGetValue(key, out var ps) && ps.Type == "Boolean" ? 35 : 15;

        var widthOf = keys.ToDictionary(k => k, k => resolved.ContainsKey(k) ? WidthOf(k) : PadWidth(k));

        // Build link metadata: for each source key, the set of (targetKey, pinIndex) pairs.
        // pinIndex = the 0-based index of the target pin among that node's *visible* input pins.
        var linkMeta = keys.ToDictionary(k => k, _ => new List<(string toKey, int pinIdx)>());
        foreach (var link in spec.Links)
        {
            var fromKey = link.From.Split('.')[0];
            var toKey   = link.To.Split('.')[0];
            // Skip raw 22-char VL IDs (wiring into pre-existing patch nodes)
            if (!keys.Contains(fromKey) || !keys.Contains(toKey)) continue;
            if (fromKey.Length >= 22 || toKey.Length >= 22) continue;

            // Determine pin index in target node's visible input list
            int pinIdx = 0;
            var dot = link.To.IndexOf('.');
            if (dot > 0 && resolved.TryGetValue(toKey, out var rTo))
            {
                var toPinName = link.To[(dot + 1)..];
                linkedPinsPerKey.TryGetValue(toKey, out var toLinked);
                valuesPerKey.TryGetValue(toKey, out var toValues);
                var visInputs = rTo.Inputs
                    .Where(p => IsPinEffectivelyVisible(p, rTo, toLinked, toValues))
                    .ToList();
                var idx = visInputs.FindIndex(p =>
                    p.Name.Equals(toPinName, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) pinIdx = idx;
            }

            // Deduplicate (same from→to pair may appear in multiple links in edge cases)
            if (!linkMeta[fromKey].Any(m => m.toKey == toKey && m.pinIdx == pinIdx))
                linkMeta[fromKey].Add((toKey, pinIdx));
        }

        // Assign X positions, deepest layer first
        var xLeft = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        var autoKeys   = keys.Where(k => !explicitBounds.Contains(k)).ToList();
        var byDepthAsc = autoKeys
            .GroupBy(k => depth[k])
            .OrderByDescending(g => g.Key); // deepest (sinks) first

        foreach (var grp in byDepthAsc)
        {
            var layer = grp.ToList();

            // Preferred center X for each node = average pin-X of already-placed successors.
            // pin-X of the j-th visible input on node N = N.left + 5 + 20*j
            var prefCenter = new Dictionary<string, double>();
            foreach (var k in layer)
            {
                var placed = linkMeta[k].Where(m => xLeft.ContainsKey(m.toKey)).ToList();
                if (placed.Count > 0)
                {
                    var sum = placed.Sum(m => (double)(xLeft[m.toKey] + 5 + 20 * m.pinIdx));
                    prefCenter[k] = sum / placed.Count;
                }
                else
                {
                    // No placed successors: default to left-aligned start position
                    prefCenter[k] = StartX + widthOf[k] / 2.0;
                }
            }

            // Sort by preferred center X (ascending = leftmost connection first)
            layer.Sort((a, b) => prefCenter[a].CompareTo(prefCenter[b]));

            // Pack left-to-right, never moving a node left of its preferred position
            // (so nodes stay near their intended successors rather than being swept far right).
            int prevRight = StartX - ColGap;
            foreach (var k in layer)
            {
                var w           = widthOf[k];
                var wantedLeft  = (int)Math.Round(prefCenter[k] - w / 2.0);
                var actualLeft  = Math.Max(prevRight + ColGap, Math.Max(StartX, wantedLeft));
                xLeft[k]        = actualLeft;
                prevRight       = actualLeft + w;
            }
        }

        // ── Emit bounds strings ───────────────────────────────────────────────
        foreach (var k in autoKeys)
        {
            var x = xLeft.TryGetValue(k, out var xl) ? xl : StartX;
            var y = rowY[depth[k]];
            var w = widthOf[k];
            result[k] = resolved.ContainsKey(k)
                ? $"{x},{y},{w},{VisualHeightOf(k)}"
                : $"{x},{y},{w},{PadHeight(k)}";  // pads: 4-value bounds with type-appropriate size
        }

        return result;
    }

    /// <summary>
    /// Re-positions ALL nodes and pads in the canvas using the complete graph from the XML.
    /// Called after every build_patch write so that multi-call scenarios (where each call
    /// only has partial graph info) still produce correct top-to-bottom layouts.
    /// Reads widths/heights from existing Bounds; reads adjacency from all Link elements.
    /// Skips 2-value Bounds (definition/container nodes like Application).
    /// </summary>
    private static void RelayoutFullCanvas(XDocument doc)
    {
        const int GapY   = 20;
        const int StartY = 40;
        const int ColGap = 20;
        const int StartX = 43;

        var canvas    = GetMainCanvas(doc);
        var appPatch  = GetApplicationPatch(doc);

        // ── Collect all positionable elements ────────────────────────────────
        // Nodes: 4-value Bounds only (skip 2-value container/definition nodes)
        // Pads:  all Pad elements have 4-value Bounds
        var elements = new List<XElement>();
        foreach (var node in canvas.Elements("Node"))
        {
            var b = node.Attribute("Bounds")?.Value;
            if (b != null && b.Split(',').Length == 4)   // only 4-value (x,y,w,h)
                elements.Add(node);
        }
        foreach (var pad in canvas.Elements("Pad"))
        {
            var b = pad.Attribute("Bounds")?.Value;
            if (b != null && b.Split(',').Length == 4)
                elements.Add(pad);
        }

        if (elements.Count == 0) return;

        // ── Build pin→element map ─────────────────────────────────────────────
        var pinToElem = new Dictionary<string, XElement>(StringComparer.Ordinal);
        foreach (var elem in elements)
        {
            // Nodes have <Pin> children; Pads have no pins (they are sources)
            foreach (var pin in elem.Elements("Pin"))
            {
                var pid = pin.Attribute("Id")?.Value;
                if (pid != null) pinToElem[pid] = elem;
            }
            // Pads themselves act as the "output pin" (their element Id is the source in links)
            var eid = elem.Attribute("Id")?.Value;
            if (eid != null) pinToElem[eid] = elem;
        }

        var elemId = elements
            .Select(e => e.Attribute("Id")?.Value)
            .OfType<string>()           // filters nulls AND narrows to string (not string?)
            .ToHashSet(StringComparer.Ordinal);

        // ── Parse existing Bounds for width and height ────────────────────────
        var widthOf  = new Dictionary<string, int>(StringComparer.Ordinal);
        var heightOf = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var elem in elements)
        {
            var id = elem.Attribute("Id")?.Value;
            if (id == null) continue;
            var parts = elem.Attribute("Bounds")?.Value.Split(',');
            widthOf[id]  = (parts?.Length >= 3 && int.TryParse(parts[2].Trim(), out var w)) ? w : 35;
            heightOf[id] = (parts?.Length >= 4 && int.TryParse(parts[3].Trim(), out var h)) ? h : 19;
        }

        // ── Read all links: build edge list (fromElemId, toElemId, toPinName) ─
        var edges = new List<(string fromId, string toId, string toPinName)>();
        foreach (var link in appPatch.Elements("Link"))
        {
            var ids = link.Attribute("Ids")?.Value?.Split(',');
            if (ids?.Length != 2) continue;
            var srcPinId = ids[0].Trim();   // output pin (source)
            var dstPinId = ids[1].Trim();   // input  pin (target)

            if (!pinToElem.TryGetValue(srcPinId, out var srcElem)) continue;
            if (!pinToElem.TryGetValue(dstPinId, out var dstElem)) continue;

            var fromId = srcElem.Attribute("Id")?.Value;
            var toId   = dstElem.Attribute("Id")?.Value;
            if (fromId == null || toId == null || fromId == toId) continue;

            // Find the target pin's Name attribute so we can compute pin index
            var dstPin = dstElem.Elements("Pin")
                .FirstOrDefault(p => p.Attribute("Id")?.Value == dstPinId);
            var toPinName = dstPin?.Attribute("Name")?.Value ?? "";

            edges.Add((fromId, toId, toPinName));
        }

        // ── Topological depth (longest path from a source) ────────────────────
        var depth = elemId.ToDictionary(id => id, _ => 0, StringComparer.Ordinal);
        for (int pass = 0; pass < elemId.Count; pass++)
        {
            foreach (var (fromId, toId, _) in edges)
            {
                if (!depth.ContainsKey(fromId) || !depth.ContainsKey(toId)) continue;
                if (depth[toId] < depth[fromId] + 1)
                    depth[toId] = depth[fromId] + 1;
            }
        }

        // ── Preserve depth floor from existing Y positions ────────────────────
        // When links fail (e.g. offline catalog with wrong pin names), the actual-link
        // depth may be 0 for nodes that ComputeLayout correctly placed at depth ≥ 1.
        // Read each element's current Y and use it as a MINIMUM depth so RelayoutFullCanvas
        // never moves a node UPWARD (to a shallower row) relative to what was already computed.
        // Typical row spacing ≈ 39 px (19 node height + 20 gap); use it for the estimate.
        const int TypicalRowSpacing = 39;
        foreach (var elem in elements)
        {
            var id = elem.Attribute("Id")?.Value;
            if (id == null || !depth.ContainsKey(id)) continue;
            var parts = elem.Attribute("Bounds")?.Value?.Split(',');
            if (parts?.Length >= 2 && int.TryParse(parts[1].Trim(), out var yPos))
            {
                var estimatedDepth = Math.Max(0, (yPos - StartY) / TypicalRowSpacing);
                if (depth[id] < estimatedDepth)
                    depth[id] = estimatedDepth;
            }
        }

        // ── Y positions: row per depth level ─────────────────────────────────
        var maxDepth = depth.Values.Count > 0 ? depth.Values.Max() : 0;
        var rowY = new int[maxDepth + 1];
        {
            int y = StartY;
            for (int d = 0; d <= maxDepth; d++)
            {
                rowY[d] = y;
                var rowH = elemId.Where(id => depth[id] == d)
                    .Select(id => heightOf.TryGetValue(id, out var h) ? h : 19)
                    .DefaultIfEmpty(19).Max();
                y += rowH + GapY;
            }
        }

        // ── Link metadata: fromId → list of (toId, pinIndex) ─────────────────
        // pinIndex = 0-based visible-input index in the target element
        var linkMeta = elemId.ToDictionary(id => id, _ => new List<(string toId, int pinIdx)>(), StringComparer.Ordinal);
        foreach (var (fromId, toId, toPinName) in edges)
        {
            if (!linkMeta.ContainsKey(fromId)) continue;
            var dstElem2 = elements.FirstOrDefault(e => e.Attribute("Id")?.Value == toId);
            int pinIdx = 0;
            if (dstElem2 != null && !string.IsNullOrEmpty(toPinName))
            {
                var visInputs = dstElem2.Elements("Pin")
                    .Where(p => p.Attribute("Kind")?.Value == "InputPin"
                             && p.Attribute("IsHidden")?.Value != "true")
                    .ToList();
                var idx = visInputs.FindIndex(p =>
                    p.Attribute("Name")?.Value?.Equals(toPinName, StringComparison.OrdinalIgnoreCase) == true);
                if (idx >= 0) pinIdx = idx;
            }
            if (!linkMeta[fromId].Any(m => m.toId == toId && m.pinIdx == pinIdx))
                linkMeta[fromId].Add((toId, pinIdx));
        }

        // ── X positions: bottom-up, pin-aware ────────────────────────────────
        var xLeft = new Dictionary<string, int>(StringComparer.Ordinal);

        var byDepthDesc = elemId
            .GroupBy(id => depth[id])
            .OrderByDescending(g => g.Key);

        foreach (var grp in byDepthDesc)
        {
            var layer = grp.ToList();

            // Preferred center X = average of (successor.left + 5 + 20*pinIdx)
            var prefCenter = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var id in layer)
            {
                var placed = linkMeta.TryGetValue(id, out var succs)
                    ? succs.Where(m => xLeft.ContainsKey(m.toId)).ToList()
                    : new List<(string toId, int pinIdx)>();
                prefCenter[id] = placed.Count > 0
                    ? placed.Sum(m => (double)(xLeft[m.toId] + 5 + 20 * m.pinIdx)) / placed.Count
                    : StartX + widthOf.GetValueOrDefault(id, 35) / 2.0;
            }

            layer.Sort((a, b) => prefCenter[a].CompareTo(prefCenter[b]));

            int prevRight = StartX - ColGap;
            foreach (var id in layer)
            {
                var w = widthOf.GetValueOrDefault(id, 35);
                var wantedLeft = (int)Math.Round(prefCenter[id] - w / 2.0);
                var actualLeft = Math.Max(prevRight + ColGap, Math.Max(StartX, wantedLeft));
                xLeft[id]  = actualLeft;
                prevRight  = actualLeft + w;
            }
        }

        // ── Update Bounds for every element ──────────────────────────────────
        foreach (var elem in elements)
        {
            var id = elem.Attribute("Id")?.Value;
            if (id == null || !xLeft.TryGetValue(id, out var x)) continue;

            var d = depth.TryGetValue(id, out var dep) ? dep : 0;
            var y = d < rowY.Length ? rowY[d] : StartY;
            var w = widthOf.GetValueOrDefault(id, 35);
            var h = heightOf.GetValueOrDefault(id, 19);

            elem.SetAttributeValue("Bounds", $"{x},{y},{w},{h}");
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static bool HasDependency(XDocument doc, string package)
    {
        return doc.Root!.Elements("NugetDependency")
            .Any(d => string.Equals(d.Attribute("Location")?.Value, package, StringComparison.OrdinalIgnoreCase));
    }

    private static XElement GetMainCanvas(XDocument doc)
    {
        var appNode = doc.Root!.Descendants("Node")
            .FirstOrDefault(n => n.Attribute("Name")?.Value == "Application")
            ?? throw new InvalidOperationException("No Application node found");
        return appNode.Descendants("Canvas")
            .FirstOrDefault(c => c.Attribute("CanvasType")?.Value == "Group")
            ?? throw new InvalidOperationException("No Group canvas found inside Application");
    }

    private static XElement GetApplicationPatch(XDocument doc)
    {
        var appNode = doc.Root!.Descendants("Node")
            .FirstOrDefault(n => n.Attribute("Name")?.Value == "Application")
            ?? throw new InvalidOperationException("No Application node found");
        return appNode.Elements("Patch").FirstOrDefault()
            ?? throw new InvalidOperationException("No inner Patch found in Application node");
    }

    private static (string Category, string Dependency) TypeCategoryFor(string typeName)
    {
        var baseName = typeName;
        // Spread<Float32> → Float32
        var lt = baseName.IndexOf('<');
        if (baseName.StartsWith("Spread<") && lt > 0)
            baseName = baseName[(lt + 1)..].TrimEnd('>');

        return baseName switch
        {
            "Vector2" => ("2D", "VL.CoreLib.vl"),
            "Vector3" => ("3D", "VL.CoreLib.vl"),
            "Vector4" => ("4D", "VL.CoreLib.vl"),
            "Matrix" => ("3D.Transform", "VL.CoreLib.vl"),
            "RGBA" or "RGB" or "HSV" or "HSL" => ("Color", "VL.CoreLib.vl"),
            _ => ("Primitive", "VL.CoreLib.vl")
        };
    }
}

internal static class BuildSpecExtensions
{
    public static bool VerosityFull(this PatchBuilderService.BuildSpec s) =>
        s.Verbosity.Equals("full", StringComparison.OrdinalIgnoreCase);
}
