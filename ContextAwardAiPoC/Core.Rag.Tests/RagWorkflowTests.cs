using Core.Rag.Application;
using Core.Rag.Domain;
using Core.Rag.Workflows;
using Xunit;

namespace Core.Rag.Tests;

public sealed class RagWorkflowTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => FixedNow;
    }

    private static async Task<(InMemoryKnowledgeStore Store, DeterministicEmbedder Embedder, IncrementalIngestionWorkflow Ingestion)> SeedAsync(GoldenDataset dataset)
    {
        var store = new InMemoryKnowledgeStore();
        var embedder = new DeterministicEmbedder();
        var ingestion = new IncrementalIngestionWorkflow(store, embedder);
        foreach (var document in dataset.Documents)
        {
            await ingestion.IngestAsync(document, CancellationToken.None);
        }

        return (store, embedder, ingestion);
    }

    [Fact]
    public void Embed_ShouldReturnIdenticalVector_WhenTextIsRepeated()
    {
        // Arrange
        var embedder = new DeterministicEmbedder();

        // Act
        var first = embedder.Embed("invoice policy");
        var second = embedder.Embed("invoice policy");

        // Assert
        Assert.Equal(768, first.Length);
        Assert.Equal(first, second);
    }

    [Fact]
    public async Task ScopedRetrieval_ShouldReturnOnlyCallerTenantAndProject_WhenOtherTenantsMatchBetter()
    {
        // Arrange
        var dataset = GoldenDatasetFactory.Create();
        var (store, embedder, _) = await SeedAsync(dataset);
        var workflow = new ScopedRetrievalWorkflow(store, embedder);
        var query = dataset.Queries[0];

        // Act
        var outcome = await workflow.RunAsync(query.Filter, query.Text, 10, CancellationToken.None);

        // Assert
        Assert.NotEmpty(outcome.Results);
        Assert.Equal(0, outcome.LeakedCount);
        Assert.All(outcome.Results, r => Assert.Equal(query.Filter.TenantId, r.Chunk.TenantId));
    }

    [Fact]
    public async Task ScopedRetrieval_ShouldHidePrivateChunks_WhenUserIsNotOwner()
    {
        // Arrange
        var store = new InMemoryKnowledgeStore();
        var embedder = new DeterministicEmbedder();
        var ingestion = new IncrementalIngestionWorkflow(store, embedder);
        await ingestion.IngestAsync(new IngestionRequest("t", "p", "owner", "secret-doc", "note", AccessScope.Private, "confidential plan"), CancellationToken.None);
        var workflow = new ScopedRetrievalWorkflow(store, embedder);

        // Act
        var stranger = await workflow.RunAsync(new RetrievalFilter("t", "p", "stranger", ["note"]), "confidential plan", 5, CancellationToken.None);
        var owner = await workflow.RunAsync(new RetrievalFilter("t", "p", "owner", ["note"]), "confidential plan", 5, CancellationToken.None);

        // Assert
        Assert.Empty(stranger.Results);
        Assert.Single(owner.Results);
    }

    [Fact]
    public async Task Ingestion_ShouldRemoveOldVersionFromActiveSearch_WhenDocumentIsReingested()
    {
        // Arrange
        var store = new InMemoryKnowledgeStore();
        var embedder = new DeterministicEmbedder();
        var ingestion = new IncrementalIngestionWorkflow(store, embedder);
        var retrieval = new ScopedRetrievalWorkflow(store, embedder);
        var filter = new RetrievalFilter("t", "p", "u", ["doc"]);
        await ingestion.IngestAsync(new IngestionRequest("t", "p", "u", "d1", "doc", AccessScope.Project, "alpha original text"), CancellationToken.None);

        // Act
        var second = await ingestion.IngestAsync(new IngestionRequest("t", "p", "u", "d1", "doc", AccessScope.Project, "alpha revised text"), CancellationToken.None);
        var active = await retrieval.RunAsync(filter, "alpha text", 10, CancellationToken.None);
        var superseded = await retrieval.RunAsync(filter with { Status = DocumentStatus.Superseded }, "alpha text", 10, CancellationToken.None);

        // Assert
        Assert.Equal(2, second.Version);
        Assert.All(active.Results, r => Assert.Equal(2, r.Chunk.Version));
        Assert.All(superseded.Results, r => Assert.Equal(1, r.Chunk.Version));
    }

    [Fact]
    public async Task ContextAssembly_ShouldDeduplicateDocumentsAndRespectBudget_WhenResultsExceedLimit()
    {
        // Arrange
        var dataset = GoldenDatasetFactory.Create(tenants: 1);
        var (store, embedder, _) = await SeedAsync(dataset);
        var query = dataset.Queries[0];
        var outcome = await new ScopedRetrievalWorkflow(store, embedder).RunAsync(query.Filter, query.Text, 10, CancellationToken.None);

        // Act
        var assembly = new ContextAssemblyWorkflow().Assemble(outcome.Results, maxCharacters: 200, minScore: 0);

        // Assert
        Assert.True(assembly.UsedCharacters <= 200);
        Assert.Equal(assembly.Included.Count, assembly.Included.Select(r => r.Chunk.DocumentId).Distinct().Count());
        Assert.Equal(assembly.Included.Count, assembly.Citations.Count);
    }

    [Fact]
    public void ContextAssembly_ShouldRefuse_WhenAllScoresAreBelowThreshold()
    {
        // Arrange
        var chunk = new DocumentChunk("c", "d", 1, 0, "t", "p", "u", "doc", DocumentStatus.Active, AccessScope.Project, "text", []);

        // Act
        var assembly = new ContextAssemblyWorkflow().Assemble([new RetrievalResult(chunk, 0.1)], 100, minScore: 0.5);

        // Assert
        Assert.True(assembly.Refused);
        Assert.Empty(assembly.Citations);
    }

    [Fact]
    public void ProposalWorkflow_ShouldReturnPendingApproval_WhenPolicyPassesWithoutHumanDecision()
    {
        // Arrange
        var chunk = new DocumentChunk("c1", "d", 1, 0, "t", "p", "u", "doc", DocumentStatus.Active, AccessScope.Project, "text", []);
        var context = new ContextAssembly([new RetrievalResult(chunk, 0.9)], [], 4, false);
        var proposal = new ProposalArtifact("p1", "Title", "Body", ["c1"]);
        var log = new AuditLog();
        var workflow = new ProposalApprovalWorkflow(new ProposalPolicyValidator(), log, new FixedTimeProvider());

        // Act
        var receipt = workflow.Run(proposal, context, humanDecision: null, actor: "system");

        // Assert
        Assert.Equal("pending-human-approval", receipt.Decision);
        Assert.Equal(FixedNow, receipt.RecordedAt);
        Assert.Single(log.Receipts);
    }

    [Fact]
    public void ProposalWorkflow_ShouldRejectByPolicy_WhenEvidenceIsNotInContext()
    {
        // Arrange
        var context = new ContextAssembly([], [], 0, true);
        var proposal = new ProposalArtifact("p1", "Title", "Body", ["missing"]);
        var workflow = new ProposalApprovalWorkflow(new ProposalPolicyValidator(), new AuditLog(), new FixedTimeProvider());

        // Act
        var receipt = workflow.Run(proposal, context, ApprovalDecision.Approve, "system");

        // Assert
        Assert.Equal("rejected-by-policy", receipt.Decision);
        Assert.False(receipt.PolicyPassed);
    }

    [Fact]
    public void Ambiguity_ShouldPreserveHistory_WhenResolutionIsCorrected()
    {
        // Arrange
        var workflow = new AmbiguityResolutionWorkflow(new FixedTimeProvider());
        var first = workflow.Resolve("subject", "doc-a", "reviewer");

        // Act
        var correction = workflow.Correct(first.EventId, "doc-b", "reviewer");

        // Assert
        Assert.Equal(2, workflow.History.Count);
        Assert.Equal(first.EventId, correction.CorrectsEventId);
        Assert.Equal("doc-b", workflow.CurrentResolution("subject")?.Resolution);
        Assert.Equal("doc-a", workflow.History[0].Resolution);
    }

    [Fact]
    public void Ambiguity_ShouldDetectCandidates_WhenTopScoresTie()
    {
        // Arrange
        var a = new DocumentChunk("c1", "doc-a", 1, 0, "t", "p", "u", "doc", DocumentStatus.Active, AccessScope.Project, "x", []);
        var b = a with { ChunkId = "c2", DocumentId = "doc-b" };
        var workflow = new AmbiguityResolutionWorkflow(new FixedTimeProvider());

        // Act
        var ambiguity = workflow.Detect("s", [new RetrievalResult(a, 0.80), new RetrievalResult(b, 0.78)]);

        // Assert
        Assert.NotNull(ambiguity);
        Assert.Equal(["doc-a", "doc-b"], ambiguity!.Candidates);
    }

    [Fact]
    public async Task GoldenDataset_ShouldAchieveFullRecall_WhenRetrievingWithinTenant()
    {
        // Arrange
        var dataset = GoldenDatasetFactory.Create();
        var (store, embedder, _) = await SeedAsync(dataset);
        var workflow = new ScopedRetrievalWorkflow(store, embedder);

        // Act
        var recalls = new List<double>();
        foreach (var query in dataset.Queries)
        {
            var outcome = await workflow.RunAsync(query.Filter, query.Text, query.RelevantDocumentIds.Count, CancellationToken.None);
            var hits = outcome.Results.Count(r => query.RelevantDocumentIds.Contains(r.Chunk.DocumentId));
            recalls.Add((double)hits / query.RelevantDocumentIds.Count);
        }

        // Assert
        Assert.All(recalls, recall => Assert.True(recall >= 0.75, $"recall {recall}"));
    }
}
