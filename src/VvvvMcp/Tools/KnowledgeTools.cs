using System.ComponentModel;
using ModelContextProtocol.Server;
using VvvvMcp.Core.Services;

namespace VvvvMcp.Tools;

[McpServerToolType]
public class KnowledgeTools
{
    private readonly KnowledgeService _knowledge;

    public KnowledgeTools(KnowledgeService knowledge)
    {
        _knowledge = knowledge;
    }

    [McpServerTool(Name = "list_knowledge")]
    [Description("List all available vvvv knowledge documents. Returns names and descriptions of all knowledge files covering vvvv concepts, file format, patching patterns, packages, custom nodes, etc. These are official/curated documents — for community forum examples and accepted answers, use search_practical or (when the vvvv_knowledge RAG collection is attached) query_knowledge_files.")]
    public object ListKnowledge()
    {
        if (!_knowledge.IsLoaded)
            return new { error = "Knowledge base not loaded." };

        var files = _knowledge.ListFiles();
        return new
        {
            count = files.Count,
            documents = files.Select(f => new { f.Name, f.Description })
        };
    }

    [McpServerTool(Name = "read_knowledge")]
    [Description("Read the full content of a vvvv knowledge document by name. Use list_knowledge first to see available documents. Official documentation only (gray book, patterns, VL concepts). The 'vl-forum-solutions' document contains curated accepted answers from the vvvv forum, compiled from the RAG pipeline.")]
    public object ReadKnowledge(
        [Description("Document name (e.g. 'vvvv-concepts', 'vl-file-format', 'vvvv-patching', 'vvvv-custom-nodes', 'vvvv-packages')")] string name)
    {
        if (!_knowledge.IsLoaded)
            return new { error = "Knowledge base not loaded." };

        var file = _knowledge.GetFile(name);
        if (file is null)
        {
            var available = _knowledge.ListFiles().Select(f => f.Name).ToList();
            return new
            {
                error = $"Knowledge document '{name}' not found.",
                available
            };
        }

        return new
        {
            name = file.Name,
            description = file.Description,
            content = file.Content
        };
    }

    [McpServerTool(Name = "search_knowledge")]
    [Description("Search across all vvvv knowledge documents for a specific topic. Returns relevant snippets from matching documents. Uses BM25 full-text search — best for exact node names, API terms, and specific vvvv concepts (e.g. 'TransformSRT', 'ForEach region', 'IObservable'). For community forum examples and real-world usage patterns, use search_practical or the OWUI vvvv_knowledge RAG collection (query_knowledge_files) for semantic/conceptual queries.")]
    public object SearchKnowledge(
        [Description("Search query (e.g. 'Spread iteration', 'TransformSRT', 'Stride RootScene', 'IOBox Float32')")] string query,
        [Description("Maximum number of results (default 3)")] int limit = 3)
    {
        if (!_knowledge.IsLoaded)
            return new { error = "Knowledge base not loaded." };

        if (string.IsNullOrWhiteSpace(query))
            return new { error = "Query cannot be empty." };

        limit = Math.Clamp(limit, 1, 10);
        var results = _knowledge.Search(query, limit);

        if (!results.Any())
            return new { query, results = Array.Empty<object>(), hint = "Try broader search terms or use list_knowledge to see available documents." };

        return new
        {
            query,
            resultCount = results.Count,
            results = results.Select(r => new
            {
                r.Name,
                r.Description,
                r.Snippet,
                score = Math.Round(r.Score, 1)
            })
        };
    }
}
