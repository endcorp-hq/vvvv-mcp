namespace VvvvMcp.Core.Services;

/// <summary>
/// Computes vvvv node Bounds widths and heights using the exact formula
/// reverse-engineered from real patches:
///
///   pin_width  = 5 + 20 * (n − 1)     where n = max(1, max(effIn, effOut))
///   text_width = sum of per-char widths (Lucida Sans Unicode, calibrated to vvvv canvas units)
///   node_width = max(pin_width, text_width + 12)   (12 = 6px padding each side)
///
/// Two-line nodes (record/class methods with a state instance pin) also include a
/// subtitle (the last segment of the category, e.g. "BezierSegment") measured in the
/// smaller type font:
///   node_width = max(node_width, subtitle_text_width + 12)
///   node_height = 26  (vs 19 for single-line)
///
/// Character widths are precomputed from GDI+ MeasureString(GenericTypographic) at
/// 96 DPI on Windows — hardcoded so results are identical regardless of the host
/// process DPI scaling (e.g. 225% display scaling in vvvv's process).
///
/// Calibration (vvvv canvas units):
///   Main font 7px → 11px GDI+ at 96 DPI: Cons=27✓ Cast=24✓ S+H≈24 LFO pin-bound@45✓
///   Subtitle font 5.5px → 8px GDI+ at 96 DPI: BezierSegment≈57 BezierKnot≈43
/// </summary>
public static class NodeSizer
{
    // ── Constants ──────────────────────────────────────────────────────────────

    /// <summary>Single-line node header height (always 19 in vvvv XML).</summary>
    public const int HeightSingleLine = 19;

    /// <summary>Two-line node header height (name + type subtitle, always 26 in vvvv XML).</summary>
    public const int HeightTwoLine = 26;

    /// <summary>Horizontal padding inside a node: 6px left + 6px right = 12px total.</summary>
    public const int HorizontalPadding = 12;

    private const int PinEdge    = 5;
    private const int PinSpacing = 20;

    // ── Per-character advance widths ───────────────────────────────────────────
    // Measured with Graphics.MeasureString(GenericTypographic) at 96 DPI on Windows.
    // Main font: Lucida Sans Unicode 11px (= vvvv's 7px canvas unit label font).
    // Subtitle font: Lucida Sans Unicode 8px (= vvvv's 5.5px type-subtitle font).

    private static readonly Dictionary<char, float> MainWidths = new()
    {
        ['A']=7.6f,  ['B']=6.3f,  ['C']=7.6f,  ['D']=8.2f,  ['E']=6.0f,
        ['F']=5.9f,  ['G']=7.9f,  ['H']=8.1f,  ['I']=3.2f,  ['J']=3.4f,
        ['K']=7.2f,  ['L']=5.9f,  ['M']=9.5f,  ['N']=8.1f,  ['O']=8.5f,
        ['P']=6.1f,  ['Q']=8.5f,  ['R']=7.0f,  ['S']=5.9f,  ['T']=7.0f,
        ['U']=7.6f,  ['V']=7.2f,  ['W']=9.4f,  ['X']=6.9f,  ['Y']=6.9f,
        ['Z']=6.6f,
        ['a']=6.1f,  ['b']=6.9f,  ['c']=5.6f,  ['d']=6.9f,  ['e']=6.1f,
        ['f']=4.0f,  ['g']=6.9f,  ['h']=6.8f,  ['i']=3.2f,  ['j']=3.3f,
        ['k']=6.4f,  ['l']=3.2f,  ['m']=10.3f, ['n']=6.8f,  ['o']=6.8f,
        ['p']=6.9f,  ['q']=6.9f,  ['r']=4.5f,  ['s']=5.6f,  ['t']=4.1f,
        ['u']=6.8f,  ['v']=5.7f,  ['w']=8.5f,  ['x']=6.7f,  ['y']=5.7f,
        ['z']=6.3f,
        ['0']=7.0f,  ['1']=7.0f,  ['2']=7.0f,  ['3']=7.0f,  ['4']=7.0f,
        ['5']=7.0f,  ['6']=7.0f,  ['7']=7.0f,  ['8']=7.0f,  ['9']=7.0f,
        [' ']=3.5f,  ['+']=8.7f,  ['-']=6.4f,  ['*']=5.3f,  ['/']=5.8f,
        ['<']=8.7f,  ['>']=8.7f,  ['=']=8.7f,  ['!']=3.5f,  ['_']=5.5f,
        ['(']=3.6f,  [')']=3.6f,  ['[']=3.6f,  [']']=3.6f,  ['.']=3.5f,
        [',']=3.5f,  [':']=3.5f,  [';']=3.5f,  ['?']=4.6f,  ['@']=9.4f,
    };

    private static readonly Dictionary<char, float> SubtitleWidths = new()
    {
        ['A']=5.5f,  ['B']=4.6f,  ['C']=5.5f,  ['D']=6.0f,  ['E']=4.3f,
        ['F']=4.3f,  ['G']=5.8f,  ['H']=5.9f,  ['I']=2.3f,  ['J']=2.5f,
        ['K']=5.2f,  ['L']=4.3f,  ['M']=6.9f,  ['N']=5.9f,  ['O']=6.2f,
        ['P']=4.4f,  ['Q']=6.2f,  ['R']=5.1f,  ['S']=4.3f,  ['T']=5.1f,
        ['U']=5.5f,  ['V']=5.2f,  ['W']=6.8f,  ['X']=5.0f,  ['Y']=5.0f,
        ['Z']=4.8f,
        ['a']=4.4f,  ['b']=5.0f,  ['c']=4.1f,  ['d']=5.0f,  ['e']=4.5f,
        ['f']=2.9f,  ['g']=5.0f,  ['h']=5.0f,  ['i']=2.3f,  ['j']=2.4f,
        ['k']=4.7f,  ['l']=2.3f,  ['m']=7.5f,  ['n']=5.0f,  ['o']=4.9f,
        ['p']=5.0f,  ['q']=5.0f,  ['r']=3.3f,  ['s']=4.1f,  ['t']=3.0f,
        ['u']=5.0f,  ['v']=4.1f,  ['w']=6.2f,  ['x']=4.9f,  ['y']=4.2f,
        ['z']=4.6f,
        ['0']=5.1f,  ['1']=5.1f,  ['2']=5.1f,  ['3']=5.1f,  ['4']=5.1f,
        ['5']=5.1f,  ['6']=5.1f,  ['7']=5.1f,  ['8']=5.1f,  ['9']=5.1f,
        [' ']=2.5f,  ['+']=6.4f,  ['-']=4.6f,  ['*']=3.9f,  ['/']=4.2f,
        ['(']=2.6f,  [')']=2.6f,  ['[']=2.6f,  [']']=2.6f,  ['.']=2.5f,
        [',']=2.5f,  [':']=2.5f,  [';']=2.5f,  ['_']=4.0f,
    };

    // Fallback width per character when not in the table (average of common chars).
    private const float MainFallback     = 6.5f;
    private const float SubtitleFallback = 4.7f;

    // ── Public API ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Measure the pixel width of <paramref name="text"/> in vvvv's main node-label font
    /// (Lucida Sans Unicode 7px canvas units).
    /// </summary>
    public static int MeasureMainText(string text)
        => MeasureWith(text, MainWidths, MainFallback);

    /// <summary>
    /// Measure the pixel width of <paramref name="text"/> in vvvv's type-subtitle font
    /// (Lucida Sans Unicode 5.5px canvas units).
    /// </summary>
    public static int MeasureSubtitleText(string text)
        => MeasureWith(text, SubtitleWidths, SubtitleFallback);

    /// <summary>
    /// Compute the XML Bounds width for a node.
    /// width = max(pin_width, text_width + 12 [, subtitle_text_width + 12])
    /// </summary>
    /// <param name="effectiveIn">Count of non-hidden input-side pins.</param>
    /// <param name="effectiveOut">Count of non-hidden output-side pins.</param>
    /// <param name="displayName">
    ///     Label shown on the node header — strip variant suffixes like " (3D)" first.
    /// </param>
    /// <param name="subtitle">
    ///     Type subtitle for record/class-method nodes (last category segment,
    ///     e.g. "BezierSegment"). Null for top-level operations/processes.
    /// </param>
    public static int NodeWidth(int effectiveIn, int effectiveOut, string displayName, string? subtitle = null)
    {
        var n        = Math.Max(1, Math.Max(effectiveIn, effectiveOut));
        var pinWidth = PinEdge + PinSpacing * (n - 1);
        var width    = Math.Max(pinWidth, MeasureMainText(displayName) + HorizontalPadding);
        if (subtitle is not null)
            width = Math.Max(width, MeasureSubtitleText(subtitle) + HorizontalPadding);
        return width;
    }

    /// <summary>
    /// Returns the XML Bounds height: 26 for two-line (record-method) nodes, 19 otherwise.
    /// </summary>
    public static int NodeHeight(bool hasTwoLineHeader)
        => hasTwoLineHeader ? HeightTwoLine : HeightSingleLine;

    // ── Internals ──────────────────────────────────────────────────────────────

    private static int MeasureWith(string text, Dictionary<char, float> table, float fallback)
    {
        float total = 0f;
        foreach (var c in text)
            total += table.TryGetValue(c, out var w) ? w : fallback;
        return Math.Max(1, (int)Math.Ceiling(total));
    }
}
