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
        _rules.Add(new EntityToChildScenesRule());
        _rules.Add(new RadiansMultiplierRule());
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

    /// <summary>
    /// Parses a link endpoint string into (key, pinName).
    /// Handles "key.Pin Name", "key" (first pin), and raw 22-char pin IDs.
    /// </summary>
    internal static (string? key, string? pin) ParseLinkEndpoint(string endpoint)
    {
        // 22-char base64 IDs have no dot and cannot be decomposed into key.pin
        if (endpoint.Length == 22 && !endpoint.Contains('.'))
            return (null, null);

        var dotIdx = endpoint.IndexOf('.');
        if (dotIdx < 0)
            return (endpoint, null);
        return (endpoint[..dotIdx], endpoint[(dotIdx + 1)..]);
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
            var (fromKey, fromPin) = SpecValidator.ParseLinkEndpoint(link.From);
            var (toKey, toPin) = SpecValidator.ParseLinkEndpoint(link.To);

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
                var (fromKey, fromPin) = SpecValidator.ParseLinkEndpoint(link.From);
                var (toKey, toPin) = SpecValidator.ParseLinkEndpoint(link.To);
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
                var (fromKey, _) = SpecValidator.ParseLinkEndpoint(link.From);
                var (toKey, _) = SpecValidator.ParseLinkEndpoint(link.To);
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

// ══════════════════════════════════════════════════════════════════════════════
// RULE: Entity wired to Child Scenes instead of Child
// ══════════════════════════════════════════════════════════════════════════════

/// <summary>
/// Detects when an Entity output is wired to RootScene.Child Scenes instead of RootScene.Child.
/// "Child Scenes" (type ISceneBase) accepts complete subscene references — NOT entities.
/// Box.Entity and other Stride model entities must connect to "Child" (the pin group for entities).
/// Instructions say: "Box.Entity → RootScene.Child".
/// </summary>
internal class EntityToChildScenesRule : ISpecValidationRule
{
    public IEnumerable<SpecWarning> Validate(
        PatchBuilderService.BuildSpec spec,
        IReadOnlyDictionary<string, ResolvedNode> resolved)
    {
        foreach (var link in spec.Links)
        {
            var (fromKey, fromPin) = SpecValidator.ParseLinkEndpoint(link.From);
            var (toKey, toPin) = SpecValidator.ParseLinkEndpoint(link.To);

            if (fromKey == null || toKey == null || toPin == null) continue;

            // Target pin must be "Child Scenes"
            if (!toPin.Equals("Child Scenes", StringComparison.OrdinalIgnoreCase)) continue;

            // Source must be an Entity-typed output
            if (!resolved.TryGetValue(fromKey, out var fromNode)) continue;
            bool isEntitySource = fromNode.Outputs.Any(p =>
                (fromPin == null || p.Name.Equals(fromPin, StringComparison.OrdinalIgnoreCase)) &&
                p.Type == "Entity");
            if (!isEntitySource) continue;

            yield return new SpecWarning(
                "stride.entity-to-child-scenes",
                "error",
                $"Link '{link.From}' → '{link.To}': Entity output is wired to 'Child Scenes' (type ISceneBase). " +
                "Entity nodes (Box, Sphere, etc.) must connect to RootScene.Child (the pin group for entities). " +
                "'Child Scenes' is for subscribing to complete ISceneBase references, not entities.",
                $"Fix: change the link target from '{link.To}' to '{toKey}.Child'",
                new SpecFix(
                    ReplaceLinks: new() { new SpecFix.LinkReplace(link.From, link.To, link.From, $"{toKey}.Child") }
                )
            );
        }
    }
}

// ══════════════════════════════════════════════════════════════════════════════
// RULE: Radians/degrees conversion multiplier
// ══════════════════════════════════════════════════════════════════════════════

/// <summary>
/// Detects when a math node (*, Multiply, Map) has a pin value ≈ 2π (6.283) or 360,
/// which indicates the LLM is converting LFO.Phase to radians or degrees.
/// vvvv uses CYCLES (0..1 = full turn) for ALL rotation inputs — no conversion needed.
/// LFO.Phase (0..1) should wire DIRECTLY to rotation pins.
/// </summary>
internal class RadiansMultiplierRule : ISpecValidationRule
{
    private static readonly (double Value, string Name)[] ConversionSignals =
    [
        (2 * Math.PI, "2π (radians)"),
        (360.0, "360 (degrees)"),
        (Math.PI, "π (half-turn in radians)"),
    ];
    private const double Tolerance = 0.02;

    private static readonly HashSet<string> MathMultiplyNodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "*", "* (Scale)", "Multiply", "Map"
    };

    public IEnumerable<SpecWarning> Validate(
        PatchBuilderService.BuildSpec spec,
        IReadOnlyDictionary<string, ResolvedNode> resolved)
    {
        // Check 1: node pin values directly set to ≈ 2π/360
        foreach (var node in spec.Nodes)
        {
            if (node.Values == null || node.Values.Count == 0) continue;
            if (!MathMultiplyNodes.Contains(node.Name ?? "")) continue;

            foreach (var (pinName, pinValue) in node.Values)
            {
                if (!double.TryParse(pinValue,
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var d)) continue;

                var match = ConversionSignals.FirstOrDefault(s => Math.Abs(d - s.Value) < Tolerance);
                if (match == default) continue;

                yield return MakeRadiansWarning(node.Key, node.Name ?? "", pinName, pinValue, match.Name);
            }
        }

        // Check 2: pads whose value ≈ 2π/360 that are wired to a multiply node
        // Pattern: pad(6.2831855) → mul.Input 2  (or Input) where mul is a * / * (Scale) node
        var multiplyNodeKeys = spec.Nodes
            .Where(n => MathMultiplyNodes.Contains(n.Name ?? ""))
            .Select(n => n.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var pad in spec.Pads)
        {
            if (string.IsNullOrWhiteSpace(pad.Value)) continue;
            if (!double.TryParse(pad.Value,
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out var d)) continue;

            var match = ConversionSignals.FirstOrDefault(s => Math.Abs(d - s.Value) < Tolerance);
            if (match == default) continue;

            // Is this pad wired into a multiply node?
            bool wiresIntoMultiply = spec.Links.Any(link =>
            {
                if (!link.From.Equals(pad.Key, StringComparison.OrdinalIgnoreCase)) return false;
                var (toKey, _) = SpecValidator.ParseLinkEndpoint(link.To);
                return toKey is not null && multiplyNodeKeys.Contains(toKey);
            });

            if (!wiresIntoMultiply) continue;

            yield return MakeRadiansWarning(pad.Key, $"pad({pad.Value})", "value", pad.Value, match.Name);
        }
    }

    private static SpecWarning MakeRadiansWarning(
        string key, string displayName, string pinName, string pinValue, string conversionName)
    {
        return new SpecWarning(
            "rotation.radians-conversion",
            "error",
            $"'{key}' ({displayName}) has value ≈ {pinValue} — this looks like a " +
            $"{conversionName} conversion. vvvv uses CYCLES (0..1 = full 360°) for ALL rotation inputs. " +
            "LFO.Phase already outputs 0..1. Wire it DIRECTLY to any rotation pin — no multiplication needed. " +
            "Remove the multiply node entirely.",
            "Fix: remove the * node and wire LFO.Phase directly to the rotation input. " +
            "For continuous Y-axis rotation use 'Rotation (Successive) [3D.Transform]' with " +
            "values {\"Angular Delta\":\"0, 0.003, 0\"} — no LFO needed at all."
        );
    }
}
