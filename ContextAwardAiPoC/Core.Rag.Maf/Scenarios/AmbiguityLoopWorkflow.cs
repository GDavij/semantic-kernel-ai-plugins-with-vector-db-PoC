using System.Diagnostics;
using Core.Rag.Domain;
using Core.Rag.Workflows;
using Infra.Observability;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI.Workflows.Checkpointing;

namespace Core.Rag.Maf.Scenarios;

/// <summary>Scenario C4: bounded clarification loop. Ambiguous evidence pauses at a request port until a person narrows the candidates.</summary>
public sealed record AmbiguityQuestion(string SubjectId, IReadOnlyList<string> Candidates, int Round);

/// <summary>The person keeps one or more candidates; keeping several triggers another round.</summary>
public sealed record AmbiguityAnswer(IReadOnlyList<string> KeepDocumentIds, string ResolvedBy);

public sealed record AmbiguityState(GroundedProposalRequest Request, string SubjectId, IReadOnlyList<RetrievalResult> Candidates, int Round);

public enum AmbiguityStatus
{
    Resolved,
    NeedsHuman
}

public sealed record AmbiguityLoopResult(
    AmbiguityStatus Status, string SubjectId, IReadOnlyList<ProvenanceCitation> Citations, IReadOnlyList<string> RemainingCandidates, int Rounds, bool Refused);

public abstract record AmbiguityOutcome;

public sealed record AwaitingClarification(CheckpointInfo Checkpoint, AmbiguityQuestion Question) : AmbiguityOutcome;

public sealed record LoopCompleted(AmbiguityLoopResult Result) : AmbiguityOutcome;

public static class AmbiguityIds
{
    public const string WorkflowName = "ambiguity-loop";
    public const string Start = "ambiguity-start";
    public const string Detect = "ambiguity-detect";
    public const string Port = "ambiguity-port";
    public const string Apply = "ambiguity-apply";
    public const string Scope = "ambiguity";
    public const string StateKey = "state";
}

/// <summary>Converts the assembled context into the loop state (round 0), or finishes when nothing was retrieved.</summary>
[SendsMessage(typeof(AmbiguityState))]
[YieldsOutput(typeof(AmbiguityLoopResult))]
public sealed class StartAmbiguityExecutor() : Executor<AssembledContext>(AmbiguityIds.Start)
{
    public override async ValueTask HandleAsync(AssembledContext message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        var subject = ProposalIdentity.For(message.Request.Query);
        if (message.Assembly.Refused)
        {
            await context.YieldOutputAsync(new AmbiguityLoopResult(AmbiguityStatus.Resolved, subject, [], [], 0, Refused: true), cancellationToken);
            return;
        }

        await context.SendMessageAsync(new AmbiguityState(message.Request, subject, Slim(message.Assembly.Included), 0), cancellationToken: cancellationToken);
    }

    internal static IReadOnlyList<RetrievalResult> Slim(IReadOnlyList<RetrievalResult> results) =>
        [.. results.Select(r => r with { Chunk = r.Chunk with { Embedding = [] } })];
}

/// <summary>Detects a tie within the margin. No tie: yields the result. A tie: stores the state and asks the person, unless the round limit is hit.</summary>
[SendsMessage(typeof(AmbiguityQuestion))]
[YieldsOutput(typeof(AmbiguityLoopResult))]
public sealed class DetectAmbiguityExecutor(AmbiguityResolutionWorkflow resolution, int maxRounds)
    : Executor<AmbiguityState>(AmbiguityIds.Detect)
{
    public override async ValueTask HandleAsync(AmbiguityState message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        var ambiguity = resolution.Detect(message.SubjectId, message.Candidates);
        using var rounds = RagTelemetry.Source.StartActivity("ambiguity.rounds");
        rounds?.SetTag("rounds", message.Round);

        if (ambiguity is null)
        {
            await context.YieldOutputAsync(Result(message, AmbiguityStatus.Resolved), cancellationToken);
            return;
        }

        using var detected = RagTelemetry.Source.StartActivity("ambiguity.detected");
        detected?.SetTag("subject", message.SubjectId);
        detected?.SetTag("candidates", ambiguity.Candidates.Count);

        if (message.Round >= maxRounds)
        {
            await context.YieldOutputAsync(Result(message, AmbiguityStatus.NeedsHuman), cancellationToken);
            return;
        }

        await context.QueueStateUpdateAsync(AmbiguityIds.StateKey, message, AmbiguityIds.Scope, cancellationToken);
        await context.SendMessageAsync(new AmbiguityQuestion(message.SubjectId, ambiguity.Candidates, message.Round + 1), cancellationToken: cancellationToken);
    }

    private AmbiguityLoopResult Result(AmbiguityState state, AmbiguityStatus status)
    {
        var ambiguity = resolution.Detect(state.SubjectId, state.Candidates);
        var citations = state.Candidates
            .Select(r => new ProvenanceCitation(r.Chunk.DocumentId, r.Chunk.Version, r.Chunk.ChunkIndex, r.Score))
            .ToArray();
        return new AmbiguityLoopResult(status, state.SubjectId, citations, ambiguity?.Candidates ?? [], state.Round, Refused: false);
    }
}

/// <summary>Records the answer append-only, narrows the candidates and loops back to detection.</summary>
[SendsMessage(typeof(AmbiguityState))]
public sealed class ApplyResolutionExecutor(AmbiguityResolutionWorkflow resolution) : Executor<AmbiguityAnswer>(AmbiguityIds.Apply)
{
    public override async ValueTask HandleAsync(AmbiguityAnswer message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        var state = await context.ReadStateAsync<AmbiguityState>(AmbiguityIds.StateKey, AmbiguityIds.Scope, cancellationToken)
            ?? throw new InvalidOperationException("No ambiguity state to resolve.");
        var keep = message.KeepDocumentIds.ToHashSet(StringComparer.Ordinal);
        var narrowed = state.Candidates.Where(c => keep.Contains(c.Chunk.DocumentId)).ToArray();
        if (narrowed.Length == 0)
        {
            throw new InvalidOperationException("The answer keeps none of the offered candidates.");
        }

        var recorded = resolution.Resolve(state.SubjectId, string.Join(',', narrowed.Select(c => c.Chunk.DocumentId).Distinct(StringComparer.Ordinal)), message.ResolvedBy);
        using var resolved = RagTelemetry.Source.StartActivity("ambiguity.resolved");
        resolved?.SetTag("resolved_by", message.ResolvedBy);
        resolved?.SetTag("corrects", recorded.CorrectsEventId ?? "none");

        await context.SendMessageAsync(state with { Candidates = narrowed, Round = state.Round + 1 }, cancellationToken: cancellationToken);
    }
}

/// <summary>Host for scenario C4. <see cref="History"/> exposes the append-only resolution events.</summary>
public sealed class AmbiguityLoopWorkflow(
    IKnowledgeStore store,
    IEmbedder embedder,
    AmbiguityResolutionWorkflow resolution,
    DirectoryInfo checkpointDirectory,
    int maxRounds = 3)
{
    public IReadOnlyList<AmbiguityResolutionEvent> History => resolution.History;

    public static Workflow Build(IKnowledgeStore store, IEmbedder embedder, AmbiguityResolutionWorkflow resolution, int maxRounds)
    {
        var retrieve = new RetrievalExecutor(new ScopedRetrievalWorkflow(store, embedder));
        var assemble = new ContextAssemblyExecutor(new ContextAssemblyWorkflow());
        var start = new StartAmbiguityExecutor();
        var detect = new DetectAmbiguityExecutor(resolution, maxRounds);
        var port = RequestPort.Create<AmbiguityQuestion, AmbiguityAnswer>(AmbiguityIds.Port);
        var apply = new ApplyResolutionExecutor(resolution);

        return new WorkflowBuilder(retrieve)
            .AddEdge(retrieve, assemble)
            .AddEdge(assemble, start)
            .AddEdge<AmbiguityState>(start, detect, condition: m => m is not null)
            .AddEdge<AmbiguityQuestion>(detect, port, condition: m => m is not null)
            .AddEdge(port, apply)
            .AddEdge<AmbiguityState>(apply, detect, condition: m => m is not null)
            .WithOutputFrom(start, detect)
            .WithName(AmbiguityIds.WorkflowName)
            .WithOpenTelemetry(activitySource: RagTelemetry.Source)
            .Build();
    }

    public async Task<AmbiguityOutcome> StartAsync(GroundedProposalRequest request, CancellationToken cancellationToken)
    {
        var workflow = Build(store, embedder, resolution, maxRounds);
        using var files = new FileSystemJsonCheckpointStore(checkpointDirectory);
        var checkpoints = CheckpointManager.CreateJson(files);
        await using var run = await InProcessExecution.RunStreamingAsync(workflow, request, checkpoints, cancellationToken: cancellationToken);
        return Outcome(await HumanLoopDrain.RunAsync<AmbiguityQuestion, AmbiguityAnswer, AmbiguityLoopResult>(run, null, cancellationToken));
    }

    public async Task<AmbiguityOutcome> ResumeAsync(CheckpointInfo checkpoint, AmbiguityAnswer answer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        ArgumentNullException.ThrowIfNull(answer);
        var workflow = Build(store, embedder, resolution, maxRounds);
        using var files = new FileSystemJsonCheckpointStore(checkpointDirectory);
        var checkpoints = CheckpointManager.CreateJson(files);
        await using var run = await InProcessExecution.ResumeStreamingAsync(workflow, checkpoint, checkpoints, cancellationToken);
        return Outcome(await HumanLoopDrain.RunAsync<AmbiguityQuestion, AmbiguityAnswer, AmbiguityLoopResult>(run, answer, cancellationToken));
    }

    /// <summary>Runs the loop to completion, asking <paramref name="responder"/> at every pause (each round resumes from the checkpoint).</summary>
    public async Task<AmbiguityLoopResult> RunAsync(
        GroundedProposalRequest request, Func<AmbiguityQuestion, AmbiguityAnswer> responder, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(responder);
        var started = Stopwatch.GetTimestamp();
        var outcome = await StartAsync(request, cancellationToken);
        while (outcome is AwaitingClarification waiting)
        {
            outcome = await ResumeAsync(waiting.Checkpoint, responder(waiting.Question), cancellationToken);
        }

        RagTelemetry.WorkflowDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, new KeyValuePair<string, object?>("scenario", "ambiguity-loop"));
        return ((LoopCompleted)outcome).Result;
    }

    private static AmbiguityOutcome Outcome(Drained<AmbiguityQuestion, AmbiguityLoopResult> drained) =>
        drained.Result is not null
            ? new LoopCompleted(drained.Result)
            : drained.Pending is not null && drained.Checkpoint is not null
                ? new AwaitingClarification(drained.Checkpoint, drained.Pending)
                : throw new InvalidOperationException("Workflow ended without output or a pending question.");
}
