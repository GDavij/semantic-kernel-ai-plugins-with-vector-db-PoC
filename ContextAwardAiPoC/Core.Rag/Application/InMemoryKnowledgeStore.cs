using Core.Rag.Domain;

namespace Core.Rag.Application;

/// <summary>Reference <see cref="IKnowledgeStore"/>; authorization is evaluated before ranking.</summary>
public sealed class InMemoryKnowledgeStore : IKnowledgeStore
{
    private const double VectorWeight = 0.7;
    private const double LexicalWeight = 0.3;

    private readonly object _gate = new();
    private readonly Dictionary<string, DocumentChunk> _chunks = [];

    public Task UpsertChunksAsync(IReadOnlyList<DocumentChunk> chunks, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            foreach (var chunk in chunks)
            {
                _chunks[Key(chunk.TenantId, chunk.ChunkId)] = chunk;
            }
        }

        return Task.CompletedTask;
    }

    public Task SupersedeDocumentAsync(string tenantId, string documentId, int upToVersion, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            foreach (var (key, chunk) in _chunks.ToArray())
            {
                if (chunk.TenantId == tenantId && chunk.DocumentId == documentId && chunk.Version <= upToVersion)
                {
                    _chunks[key] = chunk with { Status = DocumentStatus.Superseded };
                }
            }
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RetrievalResult>> SearchHybridAsync(
        RetrievalFilter filter,
        string queryText,
        float[] queryEmbedding,
        int topK,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var queryTokens = Tokenizer.Tokenize(queryText).ToHashSet();

        DocumentChunk[] snapshot;
        lock (_gate)
        {
            snapshot = [.. _chunks.Values];
        }

        IReadOnlyList<RetrievalResult> results = snapshot
            .Where(chunk => ScopeFilter.IsVisible(filter, chunk))
            .Select(chunk => new RetrievalResult(chunk, Score(chunk, queryEmbedding, queryTokens)))
            .OrderByDescending(r => r.Score)
            .ThenBy(r => r.Chunk.ChunkId, StringComparer.Ordinal)
            .Take(topK)
            .ToArray();

        return Task.FromResult(results);
    }

    public Task DeleteByTenantAsync(string tenantId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            foreach (var key in _chunks.Where(p => p.Value.TenantId == tenantId).Select(p => p.Key).ToArray())
            {
                _chunks.Remove(key);
            }
        }

        return Task.CompletedTask;
    }

    private static string Key(string tenantId, string chunkId) => $"{tenantId}/{chunkId}";

    private static double Score(DocumentChunk chunk, float[] query, HashSet<string> queryTokens)
    {
        double dot = 0;
        for (var i = 0; i < query.Length && i < chunk.Embedding.Length; i++)
        {
            dot += query[i] * chunk.Embedding[i];
        }

        var chunkTokens = Tokenizer.Tokenize(chunk.Text).ToHashSet();
        var lexical = queryTokens.Count == 0 ? 0 : (double)queryTokens.Count(chunkTokens.Contains) / queryTokens.Count;
        return (VectorWeight * dot) + (LexicalWeight * lexical);
    }
}

public static class ScopeFilter
{
    public static bool IsVisible(RetrievalFilter filter, DocumentChunk chunk) =>
        chunk.TenantId == filter.TenantId
        && chunk.ProjectId == filter.ProjectId
        && chunk.Status == filter.Status
        && filter.DocumentTypes.Contains(chunk.DocumentType)
        && chunk.AccessScope <= filter.MaxAccessScope
        && (chunk.AccessScope != AccessScope.Private || chunk.OwnerUserId == filter.UserId);
}
