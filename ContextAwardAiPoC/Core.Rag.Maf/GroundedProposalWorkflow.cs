using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Core.Rag.Domain;
using Core.Rag.Workflows;
using Infra.Observability;
using Microsoft.Agents.AI.Workflows;

namespace Core.Rag.Maf;

public sealed record GroundedProposalRequest(
    RetrievalFilter Filter,
    string Query,
    int TopK,
    int MaxContextCharacters,
    double MinScore,
    string Actor,
    ApprovalDecision? HumanDecision);

public sealed record RetrievedContext(GroundedProposalRequest Request, IReadOnlyList<RetrievalResult> Results, int LeakedCount);

public sealed record AssembledContext(GroundedProposalRequest Request, ContextAssembly Assembly);

public sealed record DraftedProposal(GroundedProposalRequest Request, ContextAssembly Assembly, ProposalArtifact Proposal);

/// <summary>Final output of the workflow.</summary>
public sealed record GroundedProposalResult(ContextAssembly Assembly, ProposalArtifact? Proposal, AuditReceipt? Receipt, bool Refused);

/// <summary>Step 1 (workflow 1): scoped hybrid retrieval with an independent leak check.</summary>
public sealed class RetrievalExecutor(ScopedRetrievalWorkflow retrieval) : Executor<GroundedProposalRequest, RetrievedContext>("retrieve")
{
    public override async ValueTask<RetrievedContext> HandleAsync(GroundedProposalRequest message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        using var activity = RagTelemetry.Source.StartActivity("rag.retrieve.step");
        var outcome = await retrieval.RunAsync(message.Filter, message.Query, message.TopK, cancellationToken);
        activity?.SetTag("leaked", outcome.LeakedCount);
        return new RetrievedContext(message, outcome.Results, outcome.LeakedCount);
    }
}

/// <summary>Step 2 (workflow 2): bounded context assembly with citations.</summary>
public sealed class ContextAssemblyExecutor(ContextAssemblyWorkflow assembly) : Executor<RetrievedContext, AssembledContext>("assemble")
{
    public override ValueTask<AssembledContext> HandleAsync(RetrievedContext message, IWorkflowContext context, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new AssembledContext(
            message.Request,
            assembly.Assemble(message.Results, message.Request.MaxContextCharacters, message.Request.MinScore)));
}

/// <summary>Stable, process-independent identifiers (string.GetHashCode is randomized per process in .NET).</summary>
public static class ProposalIdentity
{
    public static string For(string query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return $"proposal-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(query)))[..16].ToLowerInvariant()}";
    }
}

/// <summary>Step 3a: deterministic, evidence-only drafting. A model-based drafter can replace this executor without changing the contracts.</summary>
public sealed class ProposalDraftingExecutor() : Executor<AssembledContext, DraftedProposal>("draft")
{
    public override ValueTask<DraftedProposal> HandleAsync(AssembledContext message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        var evidence = message.Assembly.Included;
        var body = string.Join(" ", evidence.Select(r => $"[{r.Chunk.DocumentId}@v{r.Chunk.Version}#{r.Chunk.ChunkIndex}] {r.Chunk.Text}"));
        var proposal = new ProposalArtifact(
            ProposalId: ProposalIdentity.For(message.Request.Query),
            Title: $"Answer for: {message.Request.Query}",
            Body: body,
            EvidenceChunkIds: evidence.Select(r => r.Chunk.ChunkId).ToArray());
        return ValueTask.FromResult(new DraftedProposal(message.Request, message.Assembly, proposal));
    }
}

/// <summary>Step 3b (workflow 3): deterministic policy validation, human-approval gate and immutable receipt; yields the workflow output.</summary>
[YieldsOutput(typeof(GroundedProposalResult))]
public sealed class PolicyApprovalExecutor(ProposalApprovalWorkflow approval) : Executor<DraftedProposal>("approve")
{
    public override async ValueTask HandleAsync(DraftedProposal message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        using var activity = RagTelemetry.Source.StartActivity("policy.validate");
        var receipt = approval.Run(message.Proposal, message.Assembly, message.Request.HumanDecision, message.Request.Actor);
        activity?.SetTag("decision", receipt.Decision);
        await context.YieldOutputAsync(new GroundedProposalResult(message.Assembly, message.Proposal, receipt, Refused: false), cancellationToken);
    }
}

/// <summary>Short-circuit when the context is refused: no proposal is drafted and the refusal is the output.</summary>
[YieldsOutput(typeof(GroundedProposalResult))]
public sealed class RefusalExecutor() : Executor<AssembledContext>("refuse")
{
    public override async ValueTask HandleAsync(AssembledContext message, IWorkflowContext context, CancellationToken cancellationToken = default) =>
        await context.YieldOutputAsync(new GroundedProposalResult(message.Assembly, null, null, Refused: true), cancellationToken);
}

/// <summary>Builds and runs the Microsoft Agent Framework workflow: retrieve -> assemble -> (draft -> validate/approve | refuse).</summary>
public sealed class GroundedProposalWorkflow
{
    private readonly Workflow _workflow;

    public GroundedProposalWorkflow(IKnowledgeStore store, IEmbedder embedder, AuditLog auditLog, TimeProvider timeProvider, Func<string>? receiptIdFactory = null)
    {
        var retrieve = new RetrievalExecutor(new ScopedRetrievalWorkflow(store, embedder));
        var assemble = new ContextAssemblyExecutor(new ContextAssemblyWorkflow());
        var draft = new ProposalDraftingExecutor();
        var approve = new PolicyApprovalExecutor(new ProposalApprovalWorkflow(new ProposalPolicyValidator(), auditLog, timeProvider, receiptIdFactory));
        var refuse = new RefusalExecutor();

        _workflow = new WorkflowBuilder(retrieve)
            .AddEdge(retrieve, assemble)
            .AddEdge<AssembledContext>(assemble, draft, condition: message => message is { Assembly.Refused: false })
            .AddEdge<AssembledContext>(assemble, refuse, condition: message => message is { Assembly.Refused: true })
            .AddEdge(draft, approve)
            .WithOutputFrom(approve, refuse)
            .WithName("grounded-proposal")
            .WithOpenTelemetry(activitySource: RagTelemetry.Source)
            .Build();
    }

    public async Task<GroundedProposalResult> RunAsync(GroundedProposalRequest request, CancellationToken cancellationToken)
    {
        using var activity = RagTelemetry.Source.StartActivity("workflow.run");
        var started = Stopwatch.GetTimestamp();
        await using var run = await InProcessExecution.RunStreamingAsync(_workflow, request, cancellationToken: cancellationToken);
        GroundedProposalResult? result = null;
        await foreach (var workflowEvent in run.WatchStreamAsync(cancellationToken))
        {
            switch (workflowEvent)
            {
                case WorkflowOutputEvent output when output.Data is GroundedProposalResult data:
                    result = data;
                    break;
                case WorkflowErrorEvent error:
                    throw new InvalidOperationException($"Workflow failed: {error.Data}");
            }
        }

        RagTelemetry.WorkflowDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds);
        return result ?? throw new InvalidOperationException("Workflow completed without output.");
    }
}
