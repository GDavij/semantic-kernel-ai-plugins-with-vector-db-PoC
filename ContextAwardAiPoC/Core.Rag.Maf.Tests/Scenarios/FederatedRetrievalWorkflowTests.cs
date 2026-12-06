using Core.Rag.Application;
using Core.Rag.Domain;
using Core.Rag.Maf.Scenarios;
using Core.Rag.Workflows;

namespace Core.Rag.Maf.Tests.Scenarios;

public sealed class FederatedRetrievalWorkflowTests
{
    /// <summary>Delays every search until released, to force a chosen arrival order at the fan-in barrier.</summary>
    private sealed class GatedStore(IKnowledgeStore inner, Task gate) : IKnowledgeStore
    {
        public Task UpsertChunksAsync(IReadOnlyList<DocumentChunk> chunks, CancellationToken cancellationToken) => inner.UpsertChunksAsync(chunks, cancellationToken);

        public Task SupersedeDocumentAsync(string tenantId, string documentId, int upToVersion, CancellationToken cancellationToken) =>
            inner.SupersedeDocumentAsync(tenantId, documentId, upToVersion, cancellationToken);

        public async Task<IReadOnlyList<RetrievalResult>> SearchHybridAsync(RetrievalFilter filter, string queryText, float[] queryEmbedding, int topK, CancellationToken cancellationToken)
        {
            await gate.WaitAsync(cancellationToken);
            return await inner.SearchHybridAsync(filter, queryText, queryEmbedding, topK, cancellationToken);
        }

        public Task DeleteByTenantAsync(string tenantId, CancellationToken cancellationToken) => inner.DeleteByTenantAsync(tenantId, cancellationToken);
    }

    private sealed class ThrowingStore : IKnowledgeStore
    {
        public Task UpsertChunksAsync(IReadOnlyList<DocumentChunk> chunks, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SupersedeDocumentAsync(string tenantId, string documentId, int upToVersion, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<RetrievalResult>> SearchHybridAsync(RetrievalFilter filter, string queryText, float[] queryEmbedding, int topK, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("store offline");

        public Task DeleteByTenantAsync(string tenantId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>Ignores the authorization filter, as a faulty adapter would.</summary>
    private sealed class LeakyStore(DocumentChunk foreign) : IKnowledgeStore
    {
        public Task UpsertChunksAsync(IReadOnlyList<DocumentChunk> chunks, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SupersedeDocumentAsync(string tenantId, string documentId, int upToVersion, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<RetrievalResult>> SearchHybridAsync(RetrievalFilter filter, string queryText, float[] queryEmbedding, int topK, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RetrievalResult>>([new RetrievalResult(foreign, 0.99)]);

        public Task DeleteByTenantAsync(string tenantId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private static async Task<(Dictionary<string, InMemoryKnowledgeStore> Stores, DeterministicEmbedder Embedder, GoldenDataset Dataset)> SeedPartitionedAsync()
    {
        var embedder = new DeterministicEmbedder();
        var dataset = GoldenDatasetFactory.Create(tenants: 2, documentsPerTopic: 6);
        var stores = new Dictionary<string, InMemoryKnowledgeStore>(StringComparer.Ordinal)
        {
            ["alpha"] = new(),
            ["beta"] = new(),
            ["gamma"] = new()
        };
        var names = stores.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
        var index = 0;
        foreach (var document in dataset.Documents)
        {
            await new IncrementalIngestionWorkflow(stores[names[index++ % names.Length]], embedder).IngestAsync(document, Harness.Token());
        }

        return (stores, embedder, dataset);
    }

    private static IReadOnlyDictionary<string, IKnowledgeStore> AsStores(Dictionary<string, InMemoryKnowledgeStore> stores) =>
        stores.ToDictionary(p => p.Key, p => (IKnowledgeStore)p.Value, StringComparer.Ordinal);

    [Fact]
    public async Task Run_ShouldFuseRankingsWithRrf_WhenStoresHoldDifferentDocuments()
    {
        // Arrange
        var (stores, embedder, dataset) = await SeedPartitionedAsync();
        var request = Harness.Request(dataset.Queries[0]);
        using var spans = new SpanCollector();

        // Act
        var result = await new FederatedRetrievalWorkflow(AsStores(stores), embedder).RunAsync(request, Harness.Token());

        // Assert: the fused ranking equals an independent RRF over each store's own ranking.
        var expected = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var store in stores.Values)
        {
            var own = (await store.SearchHybridAsync(request.Filter, request.Query, embedder.Embed(request.Query), request.TopK, Harness.Token()))
                .OrderByDescending(r => r.Score).ThenBy(r => r.Chunk.ChunkId, StringComparer.Ordinal).ToArray();
            for (var rank = 0; rank < own.Length; rank++)
            {
                expected[own[rank].Chunk.ChunkId] = expected.GetValueOrDefault(own[rank].Chunk.ChunkId) + (1.0 / (60 + rank + 1));
            }
        }

        var expectedOrder = expected.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal).Take(request.TopK).Select(p => p.Key).ToArray();
        Assert.False(result.Refused);
        Assert.False(result.Degraded);
        Assert.Equal(expectedOrder, result.Ranked.Select(r => r.Result.Chunk.ChunkId).ToArray());
        Assert.Equal(3, spans.Named("federated.store").Count);
        Assert.Single(spans.Named("federated.merge"));
        Assert.Single(spans.Named("federated.run"));
    }

    [Fact]
    public async Task Run_ShouldGiveSameRanking_WhenArrivalOrderIsReversed()
    {
        // Arrange
        var (stores, embedder, dataset) = await SeedPartitionedAsync();
        var request = Harness.Request(dataset.Queries[0]);

        async Task<string[]> RunWithOrderAsync(string[] releaseOrder)
        {
            var gates = releaseOrder.ToDictionary(n => n, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), StringComparer.Ordinal);
            var gated = stores.ToDictionary(p => p.Key, p => (IKnowledgeStore)new GatedStore(p.Value, gates[p.Key].Task), StringComparer.Ordinal);
            var running = new FederatedRetrievalWorkflow(gated, embedder).RunAsync(request, Harness.Token());
            foreach (var name in releaseOrder)
            {
                gates[name].SetResult();
                await Task.Delay(20);
            }

            return [.. (await running).Ranked.Select(r => r.Result.Chunk.ChunkId)];
        }

        // Act
        var forward = await RunWithOrderAsync(["alpha", "beta", "gamma"]);
        var reversed = await RunWithOrderAsync(["gamma", "beta", "alpha"]);

        // Assert
        Assert.NotEmpty(forward);
        Assert.Equal(forward, reversed);
    }

    [Fact]
    public async Task Run_ShouldRefuseWithoutResults_WhenAStoreReturnsAnotherTenantChunk()
    {
        // Arrange
        var (stores, embedder, dataset) = await SeedPartitionedAsync();
        var foreign = (await stores["alpha"].SearchHybridAsync(dataset.Queries[8].Filter, dataset.Queries[8].Text, embedder.Embed(dataset.Queries[8].Text), 1, Harness.Token()))[0].Chunk;
        Assert.NotEqual(dataset.Queries[0].Filter.TenantId, foreign.TenantId);
        var all = AsStores(stores).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        all["delta"] = new LeakyStore(foreign);
        var log = new AuditLog();

        // Act
        var result = await new FederatedRetrievalWorkflow(all, embedder).RunAsync(Harness.Request(dataset.Queries[0]), Harness.Token());

        // Assert
        Assert.True(result.Refused);
        Assert.Equal(1, result.Leaks);
        Assert.Empty(result.Ranked);
        Assert.Empty(log.Receipts);
    }

    [Fact]
    public async Task Run_ShouldReturnDegradedPartialResult_WhenAStoreThrows()
    {
        // Arrange
        var (stores, embedder, dataset) = await SeedPartitionedAsync();
        var all = AsStores(stores).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        all["offline"] = new ThrowingStore();

        // Act
        var result = await new FederatedRetrievalWorkflow(all, embedder).RunAsync(Harness.Request(dataset.Queries[0]), Harness.Token());

        // Assert: the barrier closed and the result is marked degraded.
        Assert.False(result.Refused);
        Assert.True(result.Degraded);
        Assert.Equal(["offline"], result.FailedStores);
        Assert.NotEmpty(result.Ranked);
    }

    [Fact]
    public async Task Run_ShouldEmitStoreAndMergeSpansWithTags_WhenFederatedQueryRuns()
    {
        // Arrange
        var (stores, embedder, dataset) = await SeedPartitionedAsync();
        using var spans = new SpanCollector();

        // Act
        await new FederatedRetrievalWorkflow(AsStores(stores), embedder).RunAsync(Harness.Request(dataset.Queries[0]), Harness.Token());

        // Assert: one branch span per store with its tags, the RRF merge span, and the framework's own spans.
        var branches = spans.Named("federated.store");
        Assert.Equal(["alpha", "beta", "gamma"], branches.Select(s => s.GetTagItem("store")?.ToString() ?? string.Empty).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        Assert.All(branches, s =>
        {
            Assert.NotNull(s.GetTagItem("hits"));
            Assert.Equal(0, Convert.ToInt32(s.GetTagItem("leaked")));
        });
        var merge = Assert.Single(spans.Named("federated.merge"));
        Assert.Equal("rrf", merge.GetTagItem("method"));
        Assert.Equal(60, Convert.ToInt32(merge.GetTagItem("k")));
        Assert.Contains(spans.Spans, s => s.OperationName.StartsWith("executor.process", StringComparison.Ordinal) && s.DisplayName.Contains("federated-merge", StringComparison.Ordinal));
        Assert.Contains(spans.Spans, s => s.OperationName.StartsWith("edge_group.process", StringComparison.Ordinal));
    }
}
