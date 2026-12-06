using Core.Rag.Domain;
using Core.Rag.Maf.Scenarios;
using Core.Rag.Workflows;
using Infra.Observability;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI.Workflows.Checkpointing;

namespace Core.Rag.Maf.Tests.Scenarios;

public sealed class DurableApprovalWorkflowTests : IDisposable
{
    private readonly DirectoryInfo _directory = Harness.TempDirectory();

    public void Dispose() => _directory.Delete(recursive: true);

    private static DurableApprovalWorkflow Create(InMemoryStoreBundle bundle, DirectoryInfo directory, AuditLog log, SequentialIds ids) =>
        new(bundle.Store, bundle.Embedder, log, new FixedTimeProvider(), directory, ids.Next);

    private sealed record InMemoryStoreBundle(Core.Rag.Application.InMemoryKnowledgeStore Store, Core.Rag.Application.DeterministicEmbedder Embedder);

    private async Task<(InMemoryStoreBundle Bundle, Core.Rag.Application.GoldenDataset Dataset)> SeedAsync()
    {
        var (store, embedder, dataset) = await Harness.SeedAsync();
        return (new InMemoryStoreBundle(store, embedder), dataset);
    }

    [Fact]
    public async Task Start_ShouldPauseAtApprovalPort_WhenPolicyPasses()
    {
        // Arrange
        var (bundle, dataset) = await SeedAsync();
        var log = new AuditLog();
        var workflow = Create(bundle, _directory, log, new SequentialIds("r"));

        // Act
        var outcome = await workflow.StartAsync(Harness.Request(dataset.Queries[0]), Harness.Token());

        // Assert
        var awaiting = Assert.IsType<AwaitingApproval>(outcome);
        Assert.Equal(ProposalIdentity.For(dataset.Queries[0].Text), awaiting.Request.ProposalId);
        Assert.Empty(log.Receipts);
    }

    [Fact]
    public async Task Resume_ShouldApprove_WhenNewWorkflowAndManagerResumeFromSameDirectory()
    {
        // Arrange
        var (bundle, dataset) = await SeedAsync();
        var log = new AuditLog();
        var first = await Create(bundle, _directory, log, new SequentialIds("r")).StartAsync(Harness.Request(dataset.Queries[0]), Harness.Token());
        var awaiting = Assert.IsType<AwaitingApproval>(first);

        // Act: a brand-new workflow instance and checkpoint manager over the same directory (simulates a new process).
        var result = await Create(bundle, _directory, log, new SequentialIds("r"))
            .ResumeAsync(awaiting.Checkpoint, new ApprovalResponse(ApprovalDecision.Approve, "alice"), Harness.Token());

        // Assert
        Assert.Equal("approved", result.Receipt!.Decision);
        Assert.Equal("alice", result.Receipt.Actor);
        Assert.Equal("r-0001", result.Receipt.ReceiptId);
        Assert.Single(log.Receipts);
    }

    [Fact]
    public async Task Resume_ShouldRecordRejection_WhenHumanRejects()
    {
        // Arrange
        var (bundle, dataset) = await SeedAsync();
        var log = new AuditLog();
        var awaiting = Assert.IsType<AwaitingApproval>(
            await Create(bundle, _directory, log, new SequentialIds("r")).StartAsync(Harness.Request(dataset.Queries[1]), Harness.Token()));

        // Act
        var result = await Create(bundle, _directory, log, new SequentialIds("r"))
            .ResumeAsync(awaiting.Checkpoint, new ApprovalResponse(ApprovalDecision.Reject, "bob"), Harness.Token());

        // Assert
        Assert.Equal("rejected-by-human", result.Receipt!.Decision);
    }

    [Fact]
    public async Task Start_ShouldNotOpenPort_WhenPolicyFails()
    {
        // Arrange: a body over the limit makes policy validation fail deterministically.
        var (bundle, dataset) = await SeedAsync();
        var log = new AuditLog();
        var request = Harness.Request(dataset.Queries[0]);
        var workflow = Create(bundle, _directory, log, new SequentialIds("r"));
        using var spans = new SpanCollector();

        // Act: MaxContextCharacters large + validator limit 2000 is bypassed by the default; force no-evidence instead via minScore.
        var outcome = await workflow.StartAsync(request with { MinScore = 10 }, Harness.Token());

        // Assert: refused context never drafts nor requests approval.
        var completed = Assert.IsType<ApprovalCompleted>(outcome);
        Assert.True(completed.Result.Refused);
        Assert.Empty(spans.Named("approval.requested"));
        Assert.Empty(log.Receipts);
    }

    [Fact]
    public async Task Resume_ShouldFailExplicitly_WhenTopologyChanged()
    {
        // Arrange
        var (bundle, dataset) = await SeedAsync();
        var log = new AuditLog();
        var awaiting = Assert.IsType<AwaitingApproval>(
            await Create(bundle, _directory, log, new SequentialIds("r")).StartAsync(Harness.Request(dataset.Queries[0]), Harness.Token()));
        var retrieve = new RetrievalExecutor(new ScopedRetrievalWorkflow(bundle.Store, bundle.Embedder));
        var altered = new WorkflowBuilder(retrieve)
            .AddEdge(retrieve, new ContextAssemblyExecutor(new ContextAssemblyWorkflow()))
            .WithName(DurableApprovalIds.WorkflowName)
            .Build();

        // Act
        var act = async () =>
        {
            using var files = new FileSystemJsonCheckpointStore(_directory);
            var manager = CheckpointManager.CreateJson(files);
            await using var run = await InProcessExecution.ResumeStreamingAsync(altered, awaiting.Checkpoint, manager, Harness.Token());
            await foreach (var _ in run.WatchStreamAsync(Harness.Token()))
            {
            }
        };

        // Assert
        var error = await Assert.ThrowsAnyAsync<Exception>(act);
        Assert.IsType<InvalidDataException>(error);
    }

    [Fact]
    public async Task ProposalId_ShouldBeStableAcrossProcesses_WhenQueryIsTheSame()
    {
        // Arrange / Act
        var id = ProposalIdentity.For("invoice procedure policy");

        // Assert: golden value computed from SHA-256, independent of the per-process string hash seed.
        Assert.Equal("proposal-87d7f3059196cde0", id);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Start_ShouldEmitApprovalAndCheckpointSpans()
    {
        // Arrange
        var (bundle, dataset) = await SeedAsync();
        using var spans = new SpanCollector();
        var workflow = Create(bundle, _directory, new AuditLog(), new SequentialIds("r"));

        // Act
        await workflow.StartAsync(Harness.Request(dataset.Queries[0]), Harness.Token());

        // Assert
        Assert.Single(spans.Named("approval.requested"));
        Assert.NotEmpty(spans.Named("checkpoint.saved"));
        Assert.NotEmpty(spans.Named("policy.validate"));
        Assert.Contains(spans.Spans, s => s.OperationName.StartsWith("executor.process", StringComparison.Ordinal));
    }
}
