using Core.Rag.Application;
using Core.Rag.Domain;
using Core.Rag.Workflows;

namespace Infra.Stores.IntegrationTests;

/// <summary>Creates an isolated, initialised store backed by a real container.</summary>
public interface IStoreFixture
{
    Task<IKnowledgeStore> CreateStoreAsync();
}

/// <summary>
/// Tier 2 contract: every store must give the same answers on the deterministic golden dataset.
/// Tier 1 (offline) and Tier 3 (LLM) are reported elsewhere and never summed with these checks.
/// </summary>
public abstract class StoreContractTests(IStoreFixture fixture)
{
    private static readonly DeterministicEmbedder Embedder = new();

    // Eventually consistent stores (Weaviate, Qdrant) need a short flush window after writes.
    private static Task FlushAsync() => Task.Delay(TimeSpan.FromMilliseconds(500));

    [Fact]
    public async Task ScopedRetrieval_ShouldNeverCrossTenantOrProjectBoundaries_WhenSearchingAcrossTenants()
    {
        var store = await fixture.CreateStoreAsync();
        var dataset = GoldenDatasetFactory.Create(tenants: 2, documentsPerTopic: 3);
        var ingestion = new IncrementalIngestionWorkflow(store, Embedder);
        foreach (var document in dataset.Documents)
        {
            await ingestion.IngestAsync(document, CancellationToken.None);
        }

        await FlushAsync();

        var retrieval = new ScopedRetrievalWorkflow(store, Embedder);
        foreach (var query in dataset.Queries)
        {
            var outcome = await retrieval.RunAsync(query.Filter, query.Text, 10, CancellationToken.None);

            Assert.NotEmpty(outcome.Results);
            Assert.All(outcome.Results, r =>
            {
                Assert.Equal(query.Filter.TenantId, r.Chunk.TenantId);
                Assert.Equal(query.Filter.ProjectId, r.Chunk.ProjectId);
            });
        }
    }

    [Fact]
    public async Task ScopedRetrieval_ShouldFindRelevantDocuments_WhenQueryingTheGoldenDataset()
    {
        var store = await fixture.CreateStoreAsync();
        var dataset = GoldenDatasetFactory.Create(tenants: 2, documentsPerTopic: 3);
        var ingestion = new IncrementalIngestionWorkflow(store, Embedder);
        foreach (var document in dataset.Documents)
        {
            await ingestion.IngestAsync(document, CancellationToken.None);
        }

        await FlushAsync();

        var retrieval = new ScopedRetrievalWorkflow(store, Embedder);
        var reciprocalRanks = new List<double>();
        foreach (var query in dataset.Queries)
        {
            var outcome = await retrieval.RunAsync(query.Filter, query.Text, 10, CancellationToken.None);
            var firstHit = outcome.Results
                .Select((r, i) => (r, i))
                .FirstOrDefault(x => query.RelevantDocumentIds.Contains(x.r.Chunk.DocumentId));
            reciprocalRanks.Add(firstHit.r is null ? 0 : 1.0 / (firstHit.i + 1));
        }

        // Synthetic data and a hashing embedder: this validates plumbing and filters, not semantic quality.
        Assert.True(reciprocalRanks.Average() >= 0.9, $"MRR was {reciprocalRanks.Average():F3}");
    }

    [Fact]
    public async Task PrivateScope_ShouldBeInvisible_WhenSearchedByAnotherUser()
    {
        var store = await fixture.CreateStoreAsync();
        var ingestion = new IncrementalIngestionWorkflow(store, Embedder);
        await ingestion.IngestAsync(
            new IngestionRequest("tenant-0", "project-a", "owner", "private-doc", "policy", AccessScope.Private, "zebra secret roadmap"),
            CancellationToken.None);
        await FlushAsync();

        var embedding = Embedder.Embed("zebra secret roadmap");
        var stranger = await store.SearchHybridAsync(
            new RetrievalFilter("tenant-0", "project-a", "stranger", ["policy"]), "zebra secret roadmap", embedding, 10, CancellationToken.None);
        var owner = await store.SearchHybridAsync(
            new RetrievalFilter("tenant-0", "project-a", "owner", ["policy"]), "zebra secret roadmap", embedding, 10, CancellationToken.None);

        Assert.DoesNotContain(stranger, r => r.Chunk.DocumentId == "private-doc");
        Assert.Contains(owner, r => r.Chunk.DocumentId == "private-doc");
    }

    [Fact]
    public async Task NewDocumentVersion_ShouldSupersedeThePreviousOne_WhenIngestedForTheSameDocument()
    {
        var store = await fixture.CreateStoreAsync();
        var ingestion = new IncrementalIngestionWorkflow(store, Embedder);
        await ingestion.IngestAsync(
            new IngestionRequest("tenant-0", "project-a", "user-1", "versioned-doc", "policy", AccessScope.Project, "quokka original handbook"),
            CancellationToken.None);
        await ingestion.IngestAsync(
            new IngestionRequest("tenant-0", "project-a", "user-1", "versioned-doc", "policy", AccessScope.Project, "quokka revised handbook"),
            CancellationToken.None);
        await FlushAsync();

        var results = await store.SearchHybridAsync(
            new RetrievalFilter("tenant-0", "project-a", "user-1", ["policy"]), "quokka handbook", Embedder.Embed("quokka handbook"), 10, CancellationToken.None);
        var versioned = results.Where(r => r.Chunk.DocumentId == "versioned-doc").ToArray();

        Assert.NotEmpty(versioned);
        Assert.All(versioned, r => Assert.Equal(2, r.Chunk.Version));
    }

    [Fact]
    public async Task DeleteByTenant_ShouldRemoveOnlyThatTenant_WhenOtherTenantsHoldData()
    {
        var store = await fixture.CreateStoreAsync();
        var ingestion = new IncrementalIngestionWorkflow(store, Embedder);
        await ingestion.IngestAsync(
            new IngestionRequest("tenant-0", "project-a", "user-1", "doc-a", "policy", AccessScope.Project, "okapi onboarding checklist"),
            CancellationToken.None);
        await ingestion.IngestAsync(
            new IngestionRequest("tenant-1", "project-a", "user-1", "doc-b", "policy", AccessScope.Project, "okapi onboarding checklist"),
            CancellationToken.None);
        await FlushAsync();

        await store.DeleteByTenantAsync("tenant-0", CancellationToken.None);
        await FlushAsync();

        var embedding = Embedder.Embed("okapi onboarding checklist");
        var removed = await store.SearchHybridAsync(
            new RetrievalFilter("tenant-0", "project-a", "user-1", ["policy"]), "okapi onboarding checklist", embedding, 10, CancellationToken.None);
        var kept = await store.SearchHybridAsync(
            new RetrievalFilter("tenant-1", "project-a", "user-1", ["policy"]), "okapi onboarding checklist", embedding, 10, CancellationToken.None);

        Assert.Empty(removed);
        Assert.Contains(kept, r => r.Chunk.DocumentId == "doc-b");
    }
}
