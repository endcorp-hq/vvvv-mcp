using System.ComponentModel;
using System.Reflection;

namespace VvvvMcp;

/// <summary>Metadata about a single parameter of an MCP tool, used for OpenAPI schema generation.</summary>
public record ToolParameterInfo(
    string Name,
    string Description,
    string SchemaType,  // "string" | "boolean" | "integer" | "number"
    bool Required,
    string? DefaultValue);

/// <summary>Metadata about a single MCP tool, used for OpenAPI spec generation and HTTP invocation.</summary>
public record ToolInfo(
    string Name,
    string Description,
    Type ToolType,
    MethodInfo Method,
    IReadOnlyList<ToolParameterInfo> Parameters);

/// <summary>
/// Discovers all MCP tools by reflecting over [McpServerToolType] classes in an assembly.
/// Uses string-based attribute matching so it is robust to ModelContextProtocol package version changes.
/// </summary>
public static class ToolReflector
{
    /// <summary>Discover all MCP tools in the given assembly. Returns one entry per [McpServerTool] method.</summary>
    public static IReadOnlyList<ToolInfo> Discover(Assembly assembly)
    {
        var tools = new List<ToolInfo>();

        foreach (var type in assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && HasMcpToolTypeAttribute(t))
            .OrderBy(t => t.Name))
        {
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => !m.IsSpecialName))
            {
                var toolName = GetToolName(method);
                if (toolName is null) continue;

                var description = GetDescription(method);

                var parameters = method.GetParameters()
                    .Select(p => new ToolParameterInfo(
                        Name:         p.Name ?? $"arg{p.Position}",
                        Description:  GetParamDescription(p),
                        SchemaType:   ToSchemaType(p.ParameterType),
                        Required:     !p.HasDefaultValue,
                        DefaultValue: p.HasDefaultValue ? p.DefaultValue?.ToString() : null))
                    .ToList();

                tools.Add(new ToolInfo(toolName, description, type, method, parameters));
            }
        }

        // Sort by tool name for a stable / readable spec
        tools.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.Ordinal));
        return tools;
    }

    // ── Attribute helpers ─────────────────────────────────────────────────────

    private static bool HasMcpToolTypeAttribute(Type type) =>
        type.GetCustomAttributes()
            .Any(a => a.GetType().Name is "McpServerToolTypeAttribute");

    private static string? GetToolName(MethodInfo method)
    {
        // Look for [McpServerTool] (or [McpServerToolAttribute]) on the method
        var attr = method.GetCustomAttributes()
            .FirstOrDefault(a => a.GetType().Name is "McpServerToolAttribute");
        if (attr is null) return null;

        // Prefer the explicit Name property; fall back to the method name
        var nameProp = attr.GetType().GetProperty("Name");
        return nameProp?.GetValue(attr) as string ?? method.Name;
    }

    private static string GetDescription(MethodInfo method)
    {
        // [Description("...")] on the method (System.ComponentModel)
        var d = method.GetCustomAttribute<DescriptionAttribute>()?.Description;
        if (!string.IsNullOrWhiteSpace(d)) return d;

        // Some methods have no description — return empty string
        return string.Empty;
    }

    private static string GetParamDescription(ParameterInfo param) =>
        param.GetCustomAttribute<DescriptionAttribute>()?.Description ?? string.Empty;

    // ── Type mapping ──────────────────────────────────────────────────────────

    /// <summary>Map a C# parameter type to an OpenAPI/JSON Schema primitive type string.</summary>
    public static string ToSchemaType(Type type)
    {
        var t = Nullable.GetUnderlyingType(type) ?? type;
        if (t == typeof(string))                          return "string";
        if (t == typeof(bool))                            return "boolean";
        if (t == typeof(int) || t == typeof(long) ||
            t == typeof(short) || t == typeof(byte))      return "integer";
        if (t == typeof(float) || t == typeof(double) ||
            t == typeof(decimal))                         return "number";
        // Any other type (object, etc.) falls back to string
        return "string";
    }
}
