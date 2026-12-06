using Core.Rag.Application;
using Core.Rag.Domain;

namespace Core.Rag.Workflows;

public sealed record ScopedRetrievalOutcome(IReadOnlyList<RetrievalResult> Results, int LeakedCount);

/// <summary>Workflow 1: authorization snapshot -> hybrid retrieval -> independent leak check.</summary>
public sealed class ScopedRetrievalWorkflow(IKnowledgeStore store, IEmbedder embedder)
{
    public async Task<ScopedRetrievalOutcome> RunAsync(
        RetrievalFilter filter,
        string query,
        int topK,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(topK);

        var results = await store.SearchHybridAsync(filter, query, embedder.Embed(query), topK, cancellationToken);
        var allowed = results.Where(r => ScopeFilter.IsVisible(filter, r.Chunk)).ToArray();
        return new ScopedRetrievalOutcome(allowed, results.Count - allowed.Length);
    }
}
