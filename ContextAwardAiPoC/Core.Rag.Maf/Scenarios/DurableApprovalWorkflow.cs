using System.Diagnostics;
using Core.Rag.Domain;
using Core.Rag.Workflows;
using Infra.Observability;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI.Workflows.Checkpointing;

namespace Core.Rag.Maf.Scenarios;

/// <summary>Scenario C2: durable human approval. The workflow pauses at a <see cref="RequestPort"/>, checkpoints to disk and resumes in another process.</summary>
public sealed record ApprovalRequest(string ProposalId, string Title, string Body, IReadOnlyList<string> EvidenceChunkIds);

public sealed record ApprovalResponse(ApprovalDecision Decision, string Actor);

/// <summary>Compact copy of the drafted proposal kept in workflow state (no embeddings in the checkpoint).</summary>
public sealed record PendingProposal(ProposalArtifact Proposal, ContextAssembly Assembly, string Actor);

public sealed record PolicyRejected(PendingProposal Pending);

public abstract record DurableApprovalOutcome;

public sealed record AwaitingApproval(CheckpointInfo Checkpoint, ApprovalRequest Request) : DurableApprovalOutcome;

public sealed record ApprovalCompleted(GroundedProposalResult Result) : DurableApprovalOutcome;

public static class DurableApprovalIds
{
    public const string WorkflowName = "durable-approval";
    public const string PolicyValidate = "policy-validate";
    public const string ApprovalPort = "approval";
    public const string HumanReceipt = "receipt-human";
    public const string PolicyReceipt = "receipt-policy";
    public const string StateScope = "durable-approval";
    public const string PendingKey = "pending-proposal";
}

/// <summary>Validates deterministically; only a passing proposal reaches the human port.</summary>
[SendsMessage(typeof(ApprovalRequest))]
[SendsMessage(typeof(PolicyRejected))]
public sealed class PolicyValidationExecutor(ProposalPolicyValidator validator)
    : Executor<DraftedProposal>(DurableApprovalIds.PolicyValidate)
{
    public override async ValueTask HandleAsync(DraftedProposal message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        using var activity = RagTelemetry.Source.StartActivity("policy.validate");
        var validation = validator.Validate(message.Proposal, message.Assembly);
        activity?.SetTag("passed", validation.Passed);

        var pending = new PendingProposal(message.Proposal, Slim(message.Assembly), message.Request.Actor);
        await context.QueueStateUpdateAsync(DurableApprovalIds.PendingKey, pending, DurableApprovalIds.StateScope, cancellationToken);

        if (!validation.Passed)
        {
            await context.SendMessageAsync(new PolicyRejected(pending), cancellationToken: cancellationToken);
            return;
        }

        using var requested = RagTelemetry.Source.StartActivity("approval.requested");
        requested?.SetTag("proposal_id", message.Proposal.ProposalId);
        await context.SendMessageAsync(
            new ApprovalRequest(message.Proposal.ProposalId, message.Proposal.Title, message.Proposal.Body, message.Proposal.EvidenceChunkIds),
            cancellationToken: cancellationToken);
    }

    internal static ContextAssembly Slim(ContextAssembly assembly) =>
        assembly with { Included = [.. assembly.Included.Select(r => r with { Chunk = r.Chunk with { Embedding = [] } })] };
}

[YieldsOutput(typeof(GroundedProposalResult))]
public sealed class HumanReceiptExecutor(ProposalApprovalWorkflow approval)
    : Executor<ApprovalResponse>(DurableApprovalIds.HumanReceipt)
{
    public override async ValueTask HandleAsync(ApprovalResponse message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        var pending = await context.ReadStateAsync<PendingProposal>(DurableApprovalIds.PendingKey, DurableApprovalIds.StateScope, cancellationToken)
            ?? throw new InvalidOperationException("No pending proposal in workflow state.");
        var receipt = approval.Run(pending.Proposal, pending.Assembly, message.Decision, message.Actor);

        using var decided = RagTelemetry.Source.StartActivity("approval.decided");
        decided?.SetTag("decision", receipt.Decision);
        decided?.SetTag("actor", message.Actor);
        await context.YieldOutputAsync(new GroundedProposalResult(pending.Assembly, pending.Proposal, receipt, Refused: false), cancellationToken);
    }
}

[YieldsOutput(typeof(GroundedProposalResult))]
public sealed class PolicyRejectionReceiptExecutor(ProposalApprovalWorkflow approval)
    : Executor<PolicyRejected>(DurableApprovalIds.PolicyReceipt)
{
    public override async ValueTask HandleAsync(PolicyRejected message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        var pending = message.Pending;
        var receipt = approval.Run(pending.Proposal, pending.Assembly, humanDecision: null, pending.Actor);
        await context.YieldOutputAsync(new GroundedProposalResult(pending.Assembly, pending.Proposal, receipt, Refused: false), cancellationToken);
    }
}

/// <summary>Host: starts the workflow, reports a pause with the checkpoint, and resumes with a new workflow instance.</summary>
public sealed class DurableApprovalWorkflow(
    IKnowledgeStore store,
    IEmbedder embedder,
    AuditLog auditLog,
    TimeProvider timeProvider,
    DirectoryInfo checkpointDirectory,
    Func<string>? receiptIdFactory = null)
{
    public static Workflow Build(IKnowledgeStore store, IEmbedder embedder, AuditLog auditLog, TimeProvider timeProvider, Func<string>? receiptIdFactory = null)
    {
        var retrieve = new RetrievalExecutor(new ScopedRetrievalWorkflow(store, embedder));
        var assemble = new ContextAssemblyExecutor(new ContextAssemblyWorkflow());
        var draft = new ProposalDraftingExecutor();
        var approval = new ProposalApprovalWorkflow(new ProposalPolicyValidator(), auditLog, timeProvider, receiptIdFactory);
        var validate = new PolicyValidationExecutor(new ProposalPolicyValidator());
        var port = RequestPort.Create<ApprovalRequest, ApprovalResponse>(DurableApprovalIds.ApprovalPort);
        var humanReceipt = new HumanReceiptExecutor(approval);
        var policyReceipt = new PolicyRejectionReceiptExecutor(approval);
        var refuse = new RefusalExecutor();

        return new WorkflowBuilder(retrieve)
            .AddEdge(retrieve, assemble)
            .AddEdge<AssembledContext>(assemble, draft, condition: m => m is { Assembly.Refused: false })
            .AddEdge<AssembledContext>(assemble, refuse, condition: m => m is { Assembly.Refused: true })
            .AddEdge(draft, validate)
            .AddEdge<ApprovalRequest>(validate, port, condition: m => m is not null)
            .AddEdge<PolicyRejected>(validate, policyReceipt, condition: m => m is not null)
            .AddEdge(port, humanReceipt)
            .WithOutputFrom(humanReceipt, policyReceipt, refuse)
            .WithName(DurableApprovalIds.WorkflowName)
            .WithOpenTelemetry(activitySource: RagTelemetry.Source)
            .Build();
    }

    public async Task<DurableApprovalOutcome> StartAsync(GroundedProposalRequest request, CancellationToken cancellationToken)
    {
        var workflow = Build(store, embedder, auditLog, timeProvider, receiptIdFactory);

        // The file store holds an exclusive lock on the directory: scope it to this operation, as a separate process would.
        using var files = new FileSystemJsonCheckpointStore(checkpointDirectory);
        var checkpoints = CheckpointManager.CreateJson(files);
        await using var run = await InProcessExecution.RunStreamingAsync(workflow, request, checkpoints, cancellationToken: cancellationToken);
        return await DrainAsync(run, response: null, cancellationToken);
    }

    public async Task<GroundedProposalResult> ResumeAsync(CheckpointInfo checkpoint, ApprovalResponse response, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        ArgumentNullException.ThrowIfNull(response);
        var workflow = Build(store, embedder, auditLog, timeProvider, receiptIdFactory);
        using (var restored = RagTelemetry.Source.StartActivity("checkpoint.restored"))
        {
            restored?.SetTag("checkpoint_id", checkpoint.CheckpointId);
        }

        using var files = new FileSystemJsonCheckpointStore(checkpointDirectory);
        var checkpoints = CheckpointManager.CreateJson(files);
        await using var run = await InProcessExecution.ResumeStreamingAsync(workflow, checkpoint, checkpoints, cancellationToken);
        var outcome = await DrainAsync(run, response, cancellationToken);
        return outcome is ApprovalCompleted completed
            ? completed.Result
            : throw new InvalidOperationException("The resumed workflow paused again without a decision.");
    }

    private async Task<DurableApprovalOutcome> DrainAsync(StreamingRun run, ApprovalResponse? response, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        CheckpointInfo? last = null;
        ApprovalRequest? pending = null;
        GroundedProposalResult? result = null;

        await foreach (var workflowEvent in run.WatchStreamAsync(blockOnPendingRequest: response is not null, cancellationToken))
        {
            switch (workflowEvent)
            {
                case SuperStepCompletedEvent step when step.CompletionInfo?.Checkpoint is { } checkpoint:
                    last = checkpoint;
                    using (var saved = RagTelemetry.Source.StartActivity("checkpoint.saved"))
                    {
                        saved?.SetTag("checkpoint_id", checkpoint.CheckpointId);
                    }

                    break;
                case RequestInfoEvent requestInfo when requestInfo.Request.TryGetDataAs<ApprovalRequest>(out var request):
                    pending = request;
                    if (response is not null)
                    {
                        await run.SendResponseAsync(requestInfo.Request.CreateResponse(response));
                    }

                    break;
                case WorkflowOutputEvent output when output.Data is GroundedProposalResult data:
                    result = data;
                    break;
                case WorkflowErrorEvent error:
                    throw new InvalidOperationException($"Workflow failed: {error.Data}");
            }
        }

        RagTelemetry.WorkflowDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, new KeyValuePair<string, object?>("scenario", "approval-durable"));
        if (result is not null)
        {
            return new ApprovalCompleted(result);
        }

        return pending is not null && last is not null
            ? new AwaitingApproval(last, pending)
            : throw new InvalidOperationException("Workflow ended without output or a pending approval.");
    }
}
