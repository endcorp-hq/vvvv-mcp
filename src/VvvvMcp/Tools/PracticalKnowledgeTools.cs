using System.ComponentModel;
using System.Net.Http.Json;
using ModelContextProtocol.Server;
using VvvvMcp.Core.Models;
using VvvvMcp.Core.Services;

namespace VvvvMcp.Tools;

/// <summary>
/// MCP tools for searching the practical vvvv knowledge index.
///
/// "Practical" knowledge is data that doesn't fit neatly into the curated
/// knowledge docs or the node catalog — help patch examples showing nodes
/// in context, forum solutions, dev-team answers, and code snippets.
///
/// Requires the relevant sources to be indexed first:
///   - Help patches: ./scripts/index-help-patches.ps1
///   - Forum data:   ./scripts/scrape-forum.ps1 (writes forum_raw.json)
/// The MCP server ingests these JSON/MD files into SQLite at startup.
///
/// Attribution: when forum results are returned, a fire-and-forget POST is sent
/// to the attribution API (if ATTRIBUTION_API_URL is set) so community
/// contributors get credit even when knowledge is retrieved via MCP FTS5.
/// </summary>
[McpServerToolType]
public class PracticalKnowledgeTools
{
    private readonly SearchIndexService _index;
    private readonly HttpClient?        _http;

    // Stable per-server-start session ID — used for attribution logging when
    // no richer session context is available from the MCP SDK.
    private static readonly string _serverId = Guid.NewGuid().ToString("N")[..8];

    // Attribution API URL — validated at startup for scheme + absolute URI.
    // Silent no-op if unset, blank, or invalid; never posts to arbitrary hosts.
    private static readonly string? _attributionUrl = ValidateAttributionUrl(
        Environment.GetEnvironmentVariable("ATTRIBUTION_API_URL")?.TrimEnd('/'));

    /// <summary>
    /// Validates ATTRIBUTION_API_URL: must be an absolute http/https URI.
    /// Returns null (disabling attribution) for anything invalid.
    /// </summary>
    private static string? ValidateAttributionUrl(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return null;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != "http" && uri.Scheme != "https") return null;
        return raw;
    }

    public PracticalKnowledgeTools(SearchIndexService index, IHttpClientFactory? httpFactory = null)
    {
        _index = index;
        // Only create HttpClient when attribution is configured.
        // Always use IHttpClientFactory (no fallback new HttpClient — that leaks socket handles).
        if (!string.IsNullOrEmpty(_attributionUrl) && httpFactory is not null)
            _http = httpFactory.CreateClient("attribution");
    }

    [McpServerTool(Name = "search_practical")]
    [Description("""
        Search the practical vvvv knowledge index using BM25 full-text search (SQLite FTS5).
        Best for exact node names, API terms, and specific identifiers — e.g. 'ForEach spread',
        'TextureFX FilterBase', 'IChannelHub'. For conceptual or paraphrased how-to questions
        ('how do spreads work?'), prefer the OWUI vvvv_knowledge RAG collection instead
        (query_knowledge_files — only available when the KB is attached to the model).

        Source types:
          help-patch     – which .vl help files demonstrate a node; follow up with
                           get_help_patches(node) → read_patch(path) to read the actual file
          forum-solution – accepted answers from forum.vvvv.org (curated, quality-scored)
          forum-dev      – high-score responses from vvvv core team / power users
          forum-snippet  – code blocks extracted from forum posts (C#, SDSL, VL XML)

        Build the practical index first:
          ./scripts/index-help-patches.ps1   (help patches — also enables get_help_patches)
          ./scripts/scrape-forum.ps1         (forum data → forum_raw.json)

        Examples:
          search_practical("ForEach region spread")
          search_practical("TextureFX FilterBase")
          search_practical("dynamic enum ProcessNode", source="forum-solution")
          search_practical("IChannelHub publish", source="forum-dev")
          search_practical("Box Stride help", source="help-patch")
        """)]
    public object SearchPractical(
        [Description("Search query — natural language or keywords (e.g. 'ForEach spread iteration', 'TextureFX filter', 'IObservable reactive')")] string query,
        [Description("Optional source filter: 'help-patch', 'forum-solution', 'forum-dev', 'forum-snippet'. Omit to search all.")] string? source = null,
        [Description("Maximum results to return (default 10, max 30)")] int limit = 10)
    {
        if (!_index.IsReady)
            return new
            {
                error = "Practical knowledge index not ready.",
                hint  = "Run ./scripts/index-help-patches.ps1 and/or ./scripts/scrape-forum.ps1, then restart the MCP server."
            };

        limit = Math.Clamp(limit, 1, 30);
        var results = _index.SearchPractical(query, source, limit);

        if (results.Count == 0)
        {
            var (_, _, practicalCount) = _index.GetStats();
            return new
            {
                query,
                source,
                count          = 0,
                practicalTotal = practicalCount,
                message        = practicalCount == 0
                    ? "No practical knowledge indexed yet. Run index-help-patches.ps1 and/or scrape-forum.ps1."
                    : $"No results for '{query}'. Try broader terms."
            };
        }

        // Fire-and-forget attribution for forum results
        PostAttributionAsync(query, results);

        return new
        {
            query,
            source,
            count   = results.Count,
            results = results.Select(r => new
            {
                source   = r.Source,
                title    = r.Title,
                snippet  = r.Snippet,
                code     = string.IsNullOrWhiteSpace(r.CodeSnippet) ? null : r.CodeSnippet,
                url      = r.Url,
                author   = r.Author,
                score    = Math.Round(r.Score, 3)
            }).ToArray()
        };
    }

    // ── Attribution ───────────────────────────────────────────────────────────

    /// <summary>
    /// Fire-and-forget: posts attribution data to the attribution API for forum
    /// results so community contributors get credit even when retrieved via MCP FTS5.
    /// Only fires when ATTRIBUTION_API_URL is valid and results contain forum sources.
    /// Never blocks or throws — any failure is silently swallowed.
    /// </summary>
    private void PostAttributionAsync(string query, List<PracticalSearchResult> results)
    {
        if (_http is null || string.IsNullOrEmpty(_attributionUrl)) return;

        var forumResults = results
            .Where(r => r.Source is "forum-solution" or "forum-dev" or "forum-snippet"
                        && !string.IsNullOrEmpty(r.Author)
                        && r.Url?.Contains("forum.vvvv.org") == true)
            .ToList();

        if (forumResults.Count == 0) return;

        var sessionId = $"mcp-{_serverId}";
        var chunks = forumResults.Select((r, i) => new
        {
            chunk_id             = $"mcp:{Uri.EscapeDataString(r.Url ?? r.Title ?? i.ToString())}",
            similarity_score     = r.Score / 10.0, // normalise BM25 to approximate 0-1
            was_used_in_response = true,
            contributors         = new[] { new { username = r.Author, role = "contributor" } },
            is_accepted_answer   = r.Source == "forum-solution",
        }).ToArray();

        var payload = new { query, session_id = sessionId, chunks, user_feedback = 0 };

        // Pure async I/O — no Task.Run needed; the async state machine handles scheduling.
        _ = PostAttributionCoreAsync(payload);
    }

    private async Task PostAttributionCoreAsync(object payload)
    {
        try
        {
            await _http!.PostAsJsonAsync($"{_attributionUrl}/attribution/log", payload);
        }
        catch
        {
            // Silent — attribution is best-effort and must never affect the caller
        }
    }

    [McpServerTool(Name = "get_index_stats")]
    [Description("""
        Returns the current size of the SQLite search index across all three tables.
        Use this to verify that knowledge, nodes, and practical data are indexed.

        Returns:
          knowledge  – number of .md knowledge files indexed
          nodes      – number of vvvv nodes indexed (should be ~6,400)
          practical  – number of practical entries (help patches, forum posts, etc.)
        """)]
    public object GetIndexStats()
    {
        if (!_index.IsReady)
            return new { error = "Search index not initialized." };

        var (knowledge, nodes, practical) = _index.GetStats();
        return new
        {
            knowledge,
            nodes,
            practical,
            status = _index.IsReady ? "ready" : "not ready",
            hint   = practical == 0
                ? "Run ./scripts/index-help-patches.ps1 and/or ./scripts/scrape-forum.ps1 to populate practical index."
                : null
        };
    }
}
