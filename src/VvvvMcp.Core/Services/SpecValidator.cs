using VvvvMcp.Core.Models;

namespace VvvvMcp.Core.Services;

/// <summary>
/// A single warning or suggestion produced by pre-validation of a build_patch spec.
/// These are returned BEFORE the patch is built, giving the LLM a chance to correct mistakes
/// without creating broken patches.
/// </summary>
public record SpecWarning(
    string RuleId,          // stable identifier, e.g. "stride.missing-rootscene"
    string Severity,        // "error" | "warning" | "suggestion"
    string Message,         // human-readable description
    string? Fix = null,     // optional fix guidance text
    /// <summary>
    /// When non-null, a corrected version of the original spec that the LLM can directly
    /// re-submit to build_patch. Contains the same filePath, with nodes/pads/links modified
    /// to fix the issue. Only populated when the fix is mechanical and unambiguous.
    /// </summary>
    SpecFix? CorrectedSpec = null
);

/// <summary>
/// A corrected partial spec that can be merged or re-submitted to fix a validation error.
/// Contains only the CHANGES needed: nodes to add, links to replace, nodes/links to remove.
/// </summary>
public record SpecFix(
    List<SpecFix.NodeAdd>? AddNodes = null,
    List<SpecFix.LinkReplace>? ReplaceLinks = null,
    List<string>? RemoveNodeKeys = null
)
{
    /// <summary>Node to add to the spec.</summary>
    public record NodeAdd(string Key, string Name, string? Category = null, Dictionary<string, string>? Values = null);
    /// <summary>Replace a link: remove the link matching OldFrom→OldTo, add NewFrom→NewTo.</summary>
    public record LinkReplace(string OldFrom, string OldTo, string NewFrom, string NewTo);
}

/// <summary>
/// Interface for spec validation rules. Each rule inspects the parsed BuildSpec
/// and the resolved nodes, and may produce zero or more warnings.
/// 
/// Rules are registered in SpecValidator and run in sequence. The system is designed
/// to be extensible — add new rules for new patterns as they are discovered.
/// </summary>
public interface ISpecValidationRule
{
    /// <summary>
    /// Validate the spec against domain knowledge. Called after all nodes have been
    /// resolved but BEFORE anything is written to the .vl file.
    /// </summary>
    /// <param name="spec">The parsed build spec with nodes, pads, links.</param>
    /// <param name="resolved">Map of node key → resolved node (with full pin types).</param>
    /// <returns>Zero or more warnings. Empty = all clear for this rule.</returns>
    IEnumerable<SpecWarning> Validate(
        PatchBuilderService.BuildSpec spec,
        IReadOnlyDictionary<string, ResolvedNode> resolved);
}

/// <summary>
/// Runs all registered validation rules against a build_patch spec.
/// Returns collected warnings that are included in the build_patch response.
/// 
/// Error-severity warnings block the build (unless the LLM explicitly opts out).
/// Warning/suggestion-severity are informational but included in the response.
/// </summary>
public class SpecValidator
{
    private readonly List<ISpecValidationRule> _rules = new();

    public SpecValidator()
    {
        // Register all built-in rules. Order doesn't matter; all run independently.
        // 
        // Design philosophy: validate PATTERNS and STRUCTURAL issues, not individual type 
        // mismatches (vvvv's own type checker handles those at compile time). Focus on 
        // mistakes that produce confusing results: black screen, missing scene chain nodes.
        _rules.Add(new MissingRootSceneRule());
        _rules.Add(new PbrWithoutLightRule());
    }

    public List<SpecWarning> Validate(
        PatchBuilderService.BuildSpec spec,
        IReadOnlyDictionary<string, ResolvedNode> resolved)
    {
        var warnings = new List<SpecWarning>();
        foreach (var rule in _rules)
        {
            warnings.AddRange(rule.Validate(spec, resolved));
        }
        return warnings;
    }
}

// ══════════════════════════════════════════════════════════════════════════════
// RULE: Missing RootScene in Stride scenes
// ══════════════════════════════════════════════════════════════════════════════

/// <summary>
/// Detects when Stride entity nodes (Box, Sphere, Plane, etc.) are wired directly
/// to SceneWindow.Input without an intervening RootScene. RootScene converts
/// Entity → SceneInstance which SceneWindow.Input requires.
/// </summary>
internal class MissingRootSceneRule : ISpecValidationRule
{
    private static readonly HashSet<string> StrideEntityCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "Stride.Models", "Stride.Lights", "Stride", "Stride.Cameras"
    };

    public IEnumerable<SpecWarning> Validate(
        PatchBuilderService.BuildSpec spec,
        IReadOnlyDictionary<string, ResolvedNode> resolved)
    {
        // Check if spec has SceneWindow but no RootScene
        bool hasSceneWindow = resolved.Values.Any(r =>
            r.Name.Equals("SceneWindow", StringComparison.OrdinalIgnoreCase) &&
            r.Category.Equals("Stride", StringComparison.OrdinalIgnoreCase));

        bool hasRootScene = resolved.Values.Any(r =>
            r.Name.Equals("RootScene", StringComparison.OrdinalIgnoreCase));

        if (!hasSceneWindow || hasRootScene)
            yield break;

        // Check if any Stride entity node outputs Entity that links to SceneWindow.Input
        bool hasEntityToSceneWindowLink = spec.Links.Any(link =>
        {
            var (fromKey, fromPin) = ParseEndpoint(link.From);
            var (toKey, toPin) = ParseEndpoint(link.To);

            if (fromKey == null || toKey == null) return false;

            // Is the target SceneWindow.Input?
            if (!resolved.TryGetValue(toKey, out var toNode)) return false;
            if (!toNode.Name.Equals("SceneWindow", StringComparison.OrdinalIgnoreCase)) return false;
            if (toPin != null && !toPin.Equals("Input", StringComparison.OrdinalIgnoreCase)) return false;

            // Is the source an Entity output?
            if (!resolved.TryGetValue(fromKey, out var fromNode)) return false;
            var outputPin = fromNode.Outputs.FirstOrDefault(p =>
                fromPin == null || p.Name.Equals(fromPin, StringComparison.OrdinalIgnoreCase));
            return outputPin?.Type == "Entity";
        });

        if (hasEntityToSceneWindowLink)
        {
            // Find the specific Entity→SceneWindow links and generate the fix
            var entityToSwLinks = spec.Links.Where(link =>
            {
                var (fromKey, fromPin) = ParseEndpoint(link.From);
                var (toKey, toPin) = ParseEndpoint(link.To);
                if (fromKey == null || toKey == null) return false;
                if (!resolved.TryGetValue(toKey, out var toNode)) return false;
                if (!toNode.Name.Equals("SceneWindow", StringComparison.OrdinalIgnoreCase)) return false;
                if (toPin != null && !toPin.Equals("Input", StringComparison.OrdinalIgnoreCase)) return false;
                if (!resolved.TryGetValue(fromKey, out var fromNode)) return false;
                var outPin = fromNode.Outputs.FirstOrDefault(p =>
                    fromPin == null || p.Name.Equals(fromPin, StringComparison.OrdinalIgnoreCase));
                return outPin?.Type == "Entity";
            }).ToList();

            // Build the corrected spec: insert RootScene, redirect links
            var replaceLinks = new List<SpecFix.LinkReplace>();
            foreach (var link in entityToSwLinks)
            {
                var (fromKey, _) = ParseEndpoint(link.From);
                var (toKey, _) = ParseEndpoint(link.To);
                // Entity → SceneWindow.Input becomes Entity → rootscene.Child
                replaceLinks.Add(new SpecFix.LinkReplace(
                    link.From, link.To,
                    link.From, "rootscene.Child"
                ));
            }
            // Add the final link: rootscene.Output → scenewindow.Input
            var swKey = spec.Nodes.FirstOrDefault(n =>
                resolved.TryGetValue(n.Key, out var r) &&
                r.Name.Equals("SceneWindow", StringComparison.OrdinalIgnoreCase))?.Key ?? "sw";
            replaceLinks.Add(new SpecFix.LinkReplace("", "", "rootscene.Output", $"{swKey}.Input"));

            yield return new SpecWarning(
                "stride.missing-rootscene",
                "error",
                "Missing RootScene: Entity cannot connect directly to SceneWindow.Input (expects SceneInstance). " +
                "Insert RootScene [Stride] between them.",
                "Fix: Add RootScene to nodes[], wire entity.Entity → rootscene.Child, rootscene.Output → scenewindow.Input",
                new SpecFix(
                    AddNodes: new() { new SpecFix.NodeAdd("rootscene", "RootScene", "Stride") },
                    ReplaceLinks: replaceLinks
                )
            );
        }
        else
        {
            // Even without a direct link, having Stride entity nodes + SceneWindow but no RootScene is suspect
            bool hasStrideEntity = resolved.Values.Any(r =>
                StrideEntityCategories.Contains(r.Category) &&
                r.Outputs.Any(p => p.Type == "Entity"));

            if (hasStrideEntity)
            {
                yield return new SpecWarning(
                    "stride.missing-rootscene",
                    "warning",
                    "Scene contains Stride entities and SceneWindow but no RootScene. " +
                    "RootScene is required to convert Entity → SceneInstance for SceneWindow.Input.",
                    "Add RootScene [Stride] to nodes[], wire: entity.Entity → RootScene.Child, RootScene.Output → SceneWindow.Input"
                );
            }
        }
    }

    private static (string? key, string? pin) ParseEndpoint(string endpoint)
    {
        // Endpoint formats: "key.Pin Name", "key" (first pin), or 22-char pin id
        if (endpoint.Length == 22 && !endpoint.Contains('.'))
            return (null, null); // raw pin id — can't analyze without full context

        var dotIdx = endpoint.IndexOf('.');
        if (dotIdx < 0)
            return (endpoint, null);
        return (endpoint[..dotIdx], endpoint[(dotIdx + 1)..]);
    }
}

// ══════════════════════════════════════════════════════════════════════════════
// RULE: PBRMaterial without a light source
// ══════════════════════════════════════════════════════════════════════════════

/// <summary>
/// Detects when PBRMaterial is used in a scene that has no DirectionalLight or other
/// light source. PBR materials render completely BLACK without lighting. This catches
/// the common mistake of creating a "colored box" scene with PBR but no light.
/// Suggests using ColorMaterial instead (unlit, no light needed).
/// </summary>
internal class PbrWithoutLightRule : ISpecValidationRule
{
    private static readonly HashSet<string> PbrMaterialNodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "PBRMaterial", "PBRMaterial (Metallic)"
    };

    private static readonly HashSet<string> LightNodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "DirectionalLight", "PointLight", "SpotLight", "AmbientLight", "SkyboxLight"
    };

    public IEnumerable<SpecWarning> Validate(
        PatchBuilderService.BuildSpec spec,
        IReadOnlyDictionary<string, ResolvedNode> resolved)
    {
        bool hasPbr = resolved.Values.Any(r => PbrMaterialNodes.Contains(r.Name));
        if (!hasPbr) yield break;

        bool hasLight = resolved.Values.Any(r => LightNodes.Contains(r.Name));
        if (hasLight) yield break;

        // PBR without light — warn
        yield return new SpecWarning(
            "stride.pbr-without-light",
            "warning",
            "PBRMaterial is used but no light source (DirectionalLight, etc.) is in the scene. " +
            "PBR materials render completely BLACK without lighting. " +
            "Either add DirectionalLight [Stride.Lights].Entity → RootScene.Child, " +
            "or use ColorMaterial [Stride.Materials] instead (unlit, no light needed).",
            "Preferred fix for simple colored scenes: replace PBRMaterial with ColorMaterial. " +
            "If PBR is intentional: add {\"key\":\"light\", \"name\":\"DirectionalLight\", \"category\":\"Stride.Lights\"} " +
            "and link light.Entity → rootscene.Child"
        );
    }
}
