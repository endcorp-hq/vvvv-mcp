namespace VvvvMcp.Core.Services;

/// <summary>
/// Shared helpers for working with vvvv help patch file paths.
/// Used by both the stdio MCP server (HelpPatchTools) and the in-vvvv
/// SSE bridge (InProcessTools) to keep package inference logic in one place.
/// </summary>
public static class HelpPatchUtils
{
    /// <summary>
    /// Infer the NuGet package name from an absolute help patch path.
    ///
    /// Strategy: scan path segments from the deepest upward, looking for
    /// the conventional parent of a "help/" or "_help/" directory. Falls
    /// back to the deepest versioned segment (contains dots and digits).
    ///
    /// Examples:
    ///   C:\...\VL.CoreLib.2025.7.1\help\HowTo ForEach.vl  → VL.CoreLib.2025.7.1
    ///   C:\...\VL.Stride.2025.7\help\Reference Box.vl      → VL.Stride.2025.7
    /// </summary>
    public static string InferPackage(string path)
    {
        // Normalise path separators for platform-independent segment splitting
        var parts = path.Replace('\\', '/').Split('/');

        // Pass 1: find the help/ directory and return its parent
        for (int i = parts.Length - 1; i >= 0; i--)
        {
            var seg = parts[i];
            if (string.Equals(seg, "help",     StringComparison.OrdinalIgnoreCase) ||
                string.Equals(seg, "_help",    StringComparison.OrdinalIgnoreCase) ||
                string.Equals(seg, "examples", StringComparison.OrdinalIgnoreCase))
            {
                return i > 0 ? parts[i - 1] : "unknown";
            }
        }

        // Pass 2: fallback — deepest segment that looks like a versioned NuGet package
        // (contains at least one dot and at least one digit)
        for (int i = parts.Length - 1; i >= 0; i--)
        {
            var seg = parts[i];
            if (seg.Contains('.') && seg.Any(char.IsDigit))
                return seg;
        }

        return "unknown";
    }
}
