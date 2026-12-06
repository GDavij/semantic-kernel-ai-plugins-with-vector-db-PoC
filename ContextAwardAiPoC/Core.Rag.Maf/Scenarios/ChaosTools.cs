using Core.Rag.Domain;

namespace Core.Rag.Maf.Scenarios;

/// <summary>Fault injection for the resilient-ingestion scenario (tests and the <c>ingest-chaos</c> runner step).</summary>
public sealed class FaultInjectingKnowledgeStore(IKnowledgeStore inner, Func<int, bool> failUpsertCall) : IKnowledgeStore
{
    private int _upserts;

    public int UpsertCalls => Volatile.Read(ref _upserts);

    public Task UpsertChunksAsync(IReadOnlyList<DocumentChunk> chunks, CancellationToken cancellationToken)
    {
        var call = Interlocked.Increment(ref _upserts);
        return failUpsertCall(call)
            ? Task.FromException(new InvalidOperationException($"Injected upsert failure on call {call}."))
            : inner.UpsertChunksAsync(chunks, cancellationToken);
    }

    public Task SupersedeDocumentAsync(string tenantId, string documentId, int upToVersion, CancellationToken cancellationToken) =>
        inner.SupersedeDocumentAsync(tenantId, documentId, upToVersion, cancellationToken);

    public Task<IReadOnlyList<RetrievalResult>> SearchHybridAsync(RetrievalFilter filter, string queryText, float[] queryEmbedding, int topK, CancellationToken cancellationToken) =>
        inner.SearchHybridAsync(filter, queryText, queryEmbedding, topK, cancellationToken);

    public Task DeleteByTenantAsync(string tenantId, CancellationToken cancellationToken) =>
        inner.DeleteByTenantAsync(tenantId, cancellationToken);
}

/// <summary>Embedding service that fails transiently for the first N calls (or when <c>failWhen</c> says so), or hangs until cancelled.</summary>
public sealed class FlakyEmbeddingService(IEmbedder embedder, int failFirstCalls = 0, bool hang = false, Func<int, bool>? failWhen = null) : IEmbeddingService
{
    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    public async ValueTask<float[]> EmbedAsync(string text, CancellationToken cancellationToken)
    {
        var call = Interlocked.Increment(ref _calls);
        if (hang)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        return call <= failFirstCalls || failWhen?.Invoke(call) == true ? throw new TransientEmbeddingException($"Injected transient failure on call {call}.") : embedder.Embed(text);
    }
}
