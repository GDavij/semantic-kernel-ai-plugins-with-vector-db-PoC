using Core.Rag.Application;
using Core.Rag.Domain;
using Core.Rag.Maf;
using Core.Rag.Workflows;

namespace Core.Rag.Maf.Tests;

public sealed class GroundedProposalWorkflowTests
{
    private sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static async Task<(GroundedProposalWorkflow Workflow, AuditLog Log, GoldenDataset Dataset)> CreateAsync()
    {
        var store = new InMemoryKnowledgeStore();
        var embedder = new DeterministicEmbedder();
        var dataset = GoldenDatasetFactory.Create(tenants: 2, documentsPerTopic: 3);
        var ingestion = new IncrementalIngestionWorkflow(store, embedder);
        foreach (var document in dataset.Documents)
        {
            await ingestion.IngestAsync(document, CancellationToken.None);
        }

        var log = new AuditLog();
        return (new GroundedProposalWorkflow(store, embedder, log, new FixedTimeProvider()), log, dataset);
    }

    private static GroundedProposalRequest Request(GoldenQuery query, ApprovalDecision? decision = null, double minScore = 0.2) =>
        new(query.Filter, query.Text, TopK: 5, MaxContextCharacters: 1500, MinScore: minScore, Actor: "reviewer", HumanDecision: decision);

    [Fact]
    public async Task Run_ShouldProduceCitedProposalPendingApproval_WhenEvidenceIsAvailable()
    {
        // Arrange
        var (workflow, log, dataset) = await CreateAsync();
        var query = dataset.Queries[0];

        // Act
        var result = await workflow.RunAsync(Request(query), CancellationToken.None);

        // Assert
        Assert.False(result.Refused);
        Assert.NotNull(result.Proposal);
        Assert.NotEmpty(result.Assembly.Citations);
        Assert.All(result.Assembly.Included, r => Assert.Equal(query.Filter.TenantId, r.Chunk.TenantId));
        Assert.Equal("pending-human-approval", result.Receipt!.Decision);
        Assert.Single(log.Receipts);
    }

    [Fact]
    public async Task Run_ShouldApprove_WhenHumanApprovesAfterPolicyPasses()
    {
        // Arrange
        var (workflow, _, dataset) = await CreateAsync();

        // Act
        var result = await workflow.RunAsync(Request(dataset.Queries[1], ApprovalDecision.Approve), CancellationToken.None);

        // Assert
        Assert.Equal("approved", result.Receipt!.Decision);
        Assert.True(result.Receipt.PolicyPassed);
    }

    [Fact]
    public async Task Run_ShouldRefuseWithoutReceipt_WhenNoEvidenceReachesThreshold()
    {
        // Arrange
        var (workflow, log, dataset) = await CreateAsync();

        // Act
        var result = await workflow.RunAsync(Request(dataset.Queries[0], minScore: 10), CancellationToken.None);

        // Assert
        Assert.True(result.Refused);
        Assert.Null(result.Proposal);
        Assert.Null(result.Receipt);
        Assert.Empty(log.Receipts);
    }

    [Fact]
    public async Task Run_ShouldNotCiteOtherTenantEvidence_WhenQueryMatchesAnotherTenantBetter()
    {
        // Arrange
        var (workflow, _, dataset) = await CreateAsync();
        var otherTenantFilter = dataset.Queries[0].Filter with { TenantId = "tenant-1" };
        var request = Request(dataset.Queries[0]) with { Filter = otherTenantFilter };

        // Act
        var result = await workflow.RunAsync(request, CancellationToken.None);

        // Assert
        Assert.All(result.Assembly.Included, r => Assert.StartsWith("tenant-1", r.Chunk.DocumentId, StringComparison.Ordinal));
    }
}
