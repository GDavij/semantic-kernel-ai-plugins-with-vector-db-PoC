using Core.Rag.Application;
using Core.Rag.Domain;
using Core.Rag.Maf.Scenarios;
using Core.Rag.Workflows;

namespace Core.Rag.Maf.Tests.Scenarios;

public sealed class ResilientIngestionWorkflowTests
{
    private static readonly IngestionRequest Original = new("tenant-0", "project-a", "user-1", "doc-1", "policy", AccessScope.Project, "quokka original handbook text");
    private static readonly IngestionRequest Revised = Original with { Text = "quokka revised handbook text" };
    private static readonly ResilienceSettings Fast = new(MaxRetryAttempts: 2, RetryDelay: TimeSpan.Zero, Timeout: TimeSpan.FromSeconds(5));

    private static ResilientIngestionWorkflow Create(IKnowledgeStore store, IEmbeddingService embeddings, DocumentVersionLedger ledger, ResilienceSettings? settings = null) =>
        new(store, embeddings, ledger, TimeProvider.System, settings ?? Fast);

    private static async Task<IReadOnlyList<RetrievalResult>> ActiveAsync(IKnowledgeStore store, DeterministicEmbedder embedder, string tenant = "tenant-0")
    {
        var filter = new RetrievalFilter(tenant, "project-a", "user-1", ["policy"]);
        return await store.SearchHybridAsync(filter, "quokka handbook text", embedder.Embed("quokka handbook text"), 50, Harness.Token());
    }

    [Fact]
    public async Task Run_ShouldActivateNewVersionAfterRetries_WhenTwoTransientFailuresThenSuccess()
    {
        // Arrange
        var store = new InMemoryKnowledgeStore();
        var embedder = new DeterministicEmbedder();
        var ledger = new DocumentVersionLedger();
        await Create(store, new EmbedderService(embedder), ledger).RunAsync(Original, Harness.Token());
        var flaky = new FlakyEmbeddingService(embedder, failFirstCalls: 2);
        using var spans = new SpanCollector();

        // Act
        var result = await Create(store, flaky, ledger).RunAsync(Revised, Harness.Token());

        // Assert
        Assert.Equal(IngestionStatus.Ingested, result.Status);
        Assert.Equal(2, result.Version);
        Assert.Equal(3, result.Attempts);
        var active = await ActiveAsync(store, embedder);
        Assert.All(active, r => Assert.Equal(2, r.Chunk.Version));
        Assert.Equal(2, spans.Named("ingest.retry").Count);
    }

    [Fact]
    public async Task Run_ShouldCompensateAndKeepPreviousVersion_WhenEmbeddingFailsPermanently()
    {
        // Arrange
        var store = new InMemoryKnowledgeStore();
        var embedder = new DeterministicEmbedder();
        var ledger = new DocumentVersionLedger();
        await Create(store, new EmbedderService(embedder), ledger).RunAsync(Original, Harness.Token());
        using var spans = new SpanCollector();

        // Act
        var result = await Create(store, new FlakyEmbeddingService(embedder, failFirstCalls: 1000), ledger).RunAsync(Revised, Harness.Token());

        // Assert
        Assert.Equal(IngestionStatus.Compensated, result.Status);
        Assert.Contains("TransientEmbeddingException", result.Reason, StringComparison.Ordinal);
        var active = await ActiveAsync(store, embedder);
        Assert.NotEmpty(active);
        Assert.All(active, r => Assert.Equal(1, r.Chunk.Version));
        Assert.Single(spans.Named("ingest.compensate"));
    }

    [Fact]
    public async Task Run_ShouldRetireStagedVersion_WhenActivationUpsertFails()
    {
        // Arrange: upsert call 1 = v1, call 2 = stage v2, call 3 = activate v2 (injected failure), call 4 = compensation.
        var inner = new InMemoryKnowledgeStore();
        var embedder = new DeterministicEmbedder();
        var ledger = new DocumentVersionLedger();
        var store = new FaultInjectingKnowledgeStore(inner, call => call == 4);
        await Create(store, new EmbedderService(embedder), ledger).RunAsync(Original, Harness.Token());
        // The first run used upsert calls 1 (stage) and 2 (activate); the revised run uses 3 (stage) and 4 (activate, fails), then 5 (compensate).

        // Act
        var result = await Create(store, new EmbedderService(embedder), ledger).RunAsync(Revised, Harness.Token());

        // Assert
        Assert.Equal(IngestionStatus.Compensated, result.Status);
        var active = await ActiveAsync(inner, embedder);
        Assert.NotEmpty(active);
        Assert.All(active, r => Assert.Equal(1, r.Chunk.Version));
    }

    [Fact]
    public async Task Run_ShouldCompensateWithTimeout_WhenEmbeddingNeverCompletes()
    {
        // Arrange
        var store = new InMemoryKnowledgeStore();
        var embedder = new DeterministicEmbedder();
        var settings = new ResilienceSettings(MaxRetryAttempts: 1, RetryDelay: TimeSpan.Zero, Timeout: TimeSpan.FromMilliseconds(50));
        using var spans = new SpanCollector();

        // Act
        var result = await Create(store, new FlakyEmbeddingService(embedder, hang: true), new DocumentVersionLedger(), settings).RunAsync(Original, Harness.Token());

        // Assert
        Assert.Equal(IngestionStatus.Compensated, result.Status);
        Assert.Contains("TimeoutRejectedException", result.Reason, StringComparison.Ordinal);
        Assert.Equal(2, spans.Named("ingest.timeout").Count);
        Assert.Empty(await ActiveAsync(store, embedder));
    }

    [Fact]
    public async Task Run_ShouldNotDuplicateActiveChunks_WhenSameIngestionRunsTwice()
    {
        // Arrange
        var store = new InMemoryKnowledgeStore();
        var embedder = new DeterministicEmbedder();
        var ledger = new DocumentVersionLedger();
        var workflow = Create(store, new EmbedderService(embedder), ledger);

        // Act
        var first = await workflow.RunAsync(Original, Harness.Token());
        var second = await workflow.RunAsync(Original, Harness.Token());

        // Assert
        var active = await ActiveAsync(store, embedder);
        Assert.Equal(first.ChunkCount, active.Count);
        Assert.All(active, r => Assert.Equal(second.Version, r.Chunk.Version));
    }

    [Fact]
    public async Task Run_ShouldKeepTenantIsolation_WhenCompensationRan()
    {
        // Arrange
        var store = new InMemoryKnowledgeStore();
        var embedder = new DeterministicEmbedder();
        var ledger = new DocumentVersionLedger();
        var other = Original with { TenantId = "tenant-1", DocumentId = "doc-2" };
        await Create(store, new EmbedderService(embedder), ledger).RunAsync(other, Harness.Token());

        // Act
        var result = await Create(store, new FlakyEmbeddingService(embedder, failFirstCalls: 1000), ledger).RunAsync(Original, Harness.Token());

        // Assert
        Assert.Equal(IngestionStatus.Compensated, result.Status);
        Assert.Empty(await ActiveAsync(store, embedder, "tenant-0"));
        Assert.All(await ActiveAsync(store, embedder, "tenant-1"), r => Assert.Equal("tenant-1", r.Chunk.TenantId));
    }

    [Fact]
    public async Task Run_ShouldEmitStepRetryAndCompensateSpansWithTags_WhenEmbeddingFailsPermanently()
    {
        // Arrange
        var store = new InMemoryKnowledgeStore();
        var embedder = new DeterministicEmbedder();
        using var spans = new SpanCollector();

        // Act
        await Create(store, new FlakyEmbeddingService(embedder, failFirstCalls: 1000), new DocumentVersionLedger()).RunAsync(Original, Harness.Token());

        // Assert
        var steps = spans.Named("ingest.step").Select(s => s.GetTagItem("step")?.ToString() ?? string.Empty).ToArray();
        Assert.Contains("chunk", steps);
        Assert.Contains("embed", steps);
        Assert.DoesNotContain("upsert", steps);
        Assert.Equal([1, 2], spans.Named("ingest.retry").Select(s => Convert.ToInt32(s.GetTagItem("attempt"))).OrderBy(a => a).ToArray());
        var compensate = Assert.Single(spans.Named("ingest.compensate"));
        Assert.Equal("embed", compensate.GetTagItem("reason"));
        Assert.Equal(1, Convert.ToInt32(compensate.GetTagItem("version")));
        Assert.Contains(spans.Spans, s => s.OperationName.StartsWith("executor.process", StringComparison.Ordinal) && s.DisplayName.Contains("ingest-compensate", StringComparison.Ordinal));
    }
}
