using Core.Rag.Domain;

namespace Core.Rag.Workflows;

/// <summary>Workflow 2: bounded context assembly with per-document deduplication and citations.</summary>
public sealed class ContextAssemblyWorkflow
{
    public ContextAssembly Assemble(IReadOnlyList<RetrievalResult> results, int maxCharacters, double minScore)
    {
        ArgumentNullException.ThrowIfNull(results);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCharacters);

        var included = new List<RetrievalResult>();
        var seenDocuments = new HashSet<string>(StringComparer.Ordinal);
        var used = 0;

        foreach (var result in results.OrderByDescending(r => r.Score))
        {
            if (result.Score < minScore || !seenDocuments.Add(result.Chunk.DocumentId))
            {
                continue;
            }

            if (used + result.Chunk.Text.Length > maxCharacters)
            {
                continue;
            }

            used += result.Chunk.Text.Length;
            included.Add(result);
        }

        var citations = included
            .Select(r => new ProvenanceCitation(r.Chunk.DocumentId, r.Chunk.Version, r.Chunk.ChunkIndex, r.Score))
            .ToArray();

        return new ContextAssembly(included, citations, used, Refused: included.Count == 0);
    }
}
