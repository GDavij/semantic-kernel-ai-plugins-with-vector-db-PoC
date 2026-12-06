using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using Core.Rag.Domain;
using Core.Rag.Workflows;
using Infra.Observability;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;

namespace Core.Rag.Maf.Scenarios;

/// <summary>One scripted model turn. Exactly one of the members is used.</summary>
public sealed record ScriptStep(string? Text = null, string? Tool = null, IReadOnlyDictionary<string, object?>? Arguments = null, string? HandoffTo = null)
{
    public static ScriptStep Say(string text) => new(Text: text);

    public static ScriptStep Call(string tool, IReadOnlyDictionary<string, object?>? arguments = null) => new(Tool: tool, Arguments: arguments);

    public static ScriptStep Handoff(string agentName) => new(HandoffTo: agentName);
}

/// <summary>
/// Offline model: replays a fixed script, so the multi-agent scenario is deterministic and needs no network or LM Studio.
/// A handoff step picks the handoff tool the framework injected for the target agent.
/// </summary>
public sealed class ScriptedChatClient(IEnumerable<ScriptStep> script) : IChatClient
{
    private readonly Queue<ScriptStep> _steps = new(script);
    // Call ids must be unique across agents: the handoff conversation is shared and a repeated id would look already answered.
    private static int s_nextCallId;
    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    public IReadOnlyList<string> LastToolNames { get; private set; } = [];

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _calls);
        LastToolNames = [.. options?.Tools?.Select(t => t.Name) ?? []];
        var step = _steps.Count > 0 ? _steps.Dequeue() : ScriptStep.Say("Done.");

        AIContent content;
        if (step.HandoffTo is { } target)
        {
            var tool = options?.Tools?.FirstOrDefault(t => t.Name.Contains(Normalize(target), StringComparison.OrdinalIgnoreCase)
                    || t.Description.Contains(target, StringComparison.OrdinalIgnoreCase))?.Name
                ?? throw new InvalidOperationException(
                    $"No handoff tool for '{target}' among: {string.Join(", ", options?.Tools?.Select(t => $"{t.Name} ({t.Description})") ?? [])}.");
            content = new FunctionCallContent($"call-{Interlocked.Increment(ref s_nextCallId)}", tool, new Dictionary<string, object?>());
        }
        else if (step.Tool is { } name)
        {
            content = new FunctionCallContent($"call-{Interlocked.Increment(ref s_nextCallId)}", name, step.Arguments?.ToDictionary(p => p.Key, p => p.Value) ?? []);
        }
        else
        {
            content = new TextContent(step.Text ?? string.Empty);
        }

        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [content])));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetResponseAsync(messages, options, cancellationToken);
        foreach (var update in response.ToChatResponseUpdates())
        {
            yield return update;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }

    private static string Normalize(string value) => value.Replace("-", "_", StringComparison.Ordinal);
}

public static class PanelAgents
{
    public const string Triage = "triage_agent";
    public const string Retrieval = "retrieval_agent";
    public const string Writer = "writer_agent";
    public const string Reviewer = "reviewer_agent";

    public static readonly IReadOnlyList<string> All = [Triage, Retrieval, Writer, Reviewer];

    /// <summary>The framework prefixes executor ids with the agent name; map back to the stable agent name.</summary>
    public static string FromExecutorId(string executorId) => All.FirstOrDefault(a => executorId.StartsWith(a, StringComparison.Ordinal)) ?? executorId;
}

/// <summary>
/// Tools of the panel. The tenant, project and user come from the authenticated session passed to the constructor and are never
/// model arguments: whatever the model sends beyond <c>query</c> is ignored by the function signature.
/// </summary>
public sealed class PanelTools(
    ScopedRetrievalWorkflow retrieval, RetrievalFilter sessionFilter, ProposalApprovalWorkflow approval, string actor, int topK = 5)
{
    private readonly object _gate = new();
    private ContextAssembly? _lastAssembly;
    private string? _lastQuery;

    public int Published { get; private set; }

    /// <summary>Read-only search scoped to the session's tenant.</summary>
    public async Task<string> SearchKnowledge(string query, CancellationToken cancellationToken = default)
    {
        using var activity = RagTelemetry.Source.StartActivity("tool.call");
        activity?.SetTag("tool", "search_knowledge");
        activity?.SetTag("approved", "not-required");
        var outcome = await retrieval.RunAsync(sessionFilter, query, topK, cancellationToken);
        var assembly = new ContextAssemblyWorkflow().Assemble(outcome.Results, 1500, 0.2);
        lock (_gate)
        {
            _lastAssembly = assembly;
            _lastQuery = query;
        }

        return string.Join(" | ", assembly.Included.Select(r => $"[{r.Chunk.DocumentId}@v{r.Chunk.Version}#{r.Chunk.ChunkIndex}] {r.Chunk.Text}"));
    }

    /// <summary>Publishes the proposal built from the last search. Wrapped with an approval requirement: it never runs without a human "yes".</summary>
    public string PublishProposal(string proposalId)
    {
        using var activity = RagTelemetry.Source.StartActivity("tool.call");
        activity?.SetTag("tool", "publish_proposal");
        activity?.SetTag("approved", true);
        ContextAssembly assembly;
        string query;
        lock (_gate)
        {
            assembly = _lastAssembly ?? throw new InvalidOperationException("Search before publishing.");
            query = _lastQuery!;
        }

        var evidence = assembly.Included;
        var proposal = new ProposalArtifact(
            string.IsNullOrWhiteSpace(proposalId) ? ProposalIdentity.For(query) : proposalId,
            $"Answer for: {query}",
            string.Join(" ", evidence.Select(r => r.Chunk.Text)),
            [.. evidence.Select(r => r.Chunk.ChunkId)]);
        var receipt = approval.Run(proposal, assembly, ApprovalDecision.Approve, actor);
        Published++;
        return receipt.ReceiptId;
    }

    public IReadOnlyList<AITool> Search() => [AIFunctionFactory.Create(SearchKnowledge, "search_knowledge", "Search the knowledge base of the current tenant.")];

    public IReadOnlyList<AITool> Publish() =>
        [new ApprovalRequiredAIFunction(AIFunctionFactory.Create(PublishProposal, "publish_proposal", "Publish the proposal built from the last search."))];
}

public sealed record AgentPanelResult(
    IReadOnlyList<string> Handoffs, IReadOnlyList<string> ToolCallsRequested, int ApprovalsRequested, bool Published, bool HitTurnLimit, string FinalText);

/// <summary>Scenario C5: triage -> retrieval -> writer -> reviewer using the stable handoff orchestration, with tool approval.</summary>
public sealed class AgentPanelWorkflow(
    IReadOnlyDictionary<string, ScriptedChatClient> models, PanelTools tools, int? autonomousTurnLimit = null)
{
    // The handoff builder returns a workflow without OpenTelemetry hooks, so the agents themselves are instrumented
    // (spans "invoke_agent <name>" on the shared Rag.Workflows source).
    private AIAgent Agent(string name, string instructions, IReadOnlyList<AITool>? agentTools = null) =>
        new ChatClientAgent(models[name], new ChatClientAgentOptions
        {
            Id = name,
            Name = name,
            Description = $"{name}: {instructions}",
            ChatOptions = new ChatOptions { Instructions = instructions, Tools = agentTools is null ? null : [.. agentTools] }
        }).AsBuilder().UseOpenTelemetry(sourceName: RagTelemetry.SourceName).Build();

    public Workflow Build()
    {
        var triage = Agent(PanelAgents.Triage, "Route the request to the retrieval specialist.");
        var retrieval = Agent(PanelAgents.Retrieval, "Search the knowledge base and hand off to the writer.", tools.Search());
        var writer = Agent(PanelAgents.Writer, "Draft the answer from the evidence and hand off to the reviewer.");
        var reviewer = Agent(PanelAgents.Reviewer, "Review the draft and publish it after approval.", tools.Publish());

        var builder = AgentWorkflowBuilder.CreateHandoffBuilderWith(triage)
            .WithHandoffs(triage, [retrieval])
            .WithHandoffs(retrieval, [writer])
            .WithHandoffs(writer, [reviewer])
            .WithHandoffs([retrieval, writer, reviewer], triage);
        if (autonomousTurnLimit is { } limit)
        {
            builder = builder.WithAutonomousMode(limit);
        }

        return builder.Build();
    }

    /// <summary>Runs one user turn. <paramref name="approve"/> answers every tool-approval request.</summary>
    public async Task<AgentPanelResult> RunAsync(string userRequest, Func<string, bool> approve, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userRequest);
        ArgumentNullException.ThrowIfNull(approve);
        var started = Stopwatch.GetTimestamp();
        List<ChatMessage> messages = [new(ChatRole.User, userRequest)];
        var handoffs = new List<string>();
        var toolCalls = new List<string>();
        var approvals = 0;
        string? current = null;
        var finalText = new StringBuilder();

        await using var run = await InProcessExecution.RunStreamingAsync(Build(), messages, cancellationToken: cancellationToken);
        await run.TrySendMessageAsync(new TurnToken(emitEvents: true));
        await foreach (var workflowEvent in run.WatchStreamAsync(cancellationToken))
        {
            switch (workflowEvent)
            {
                case AgentResponseUpdateEvent update:
                    var agent = PanelAgents.FromExecutorId(update.ExecutorId);
                    if (current is not null && agent != current)
                    {
                        using var handoff = RagTelemetry.Source.StartActivity("agent.handoff");
                        handoff?.SetTag("from", current);
                        handoff?.SetTag("to", agent);
                        handoffs.Add($"{current}->{agent}");
                    }

                    current = agent;
                    finalText.Append(update.Update.Text);
                    break;
                case RequestInfoEvent request when request.Request.TryGetDataAs(out ToolApprovalRequestContent? approvalRequest):
                    approvals++;
                    var call = (FunctionCallContent)approvalRequest.ToolCall;
                    toolCalls.Add(call.Name);
                    await run.SendResponseAsync(request.Request.CreateResponse(approvalRequest.CreateResponse(approve(call.Name))));
                    break;
                case WorkflowErrorEvent error:
                    throw new InvalidOperationException($"Workflow failed: {error.Data}");
                case WorkflowOutputEvent:
                    goto done;
            }
        }

        done:
        RagTelemetry.WorkflowDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, new KeyValuePair<string, object?>("scenario", "agent-panel"));
        return new AgentPanelResult(handoffs, toolCalls, approvals, tools.Published > 0, autonomousTurnLimit is not null, finalText.ToString());
    }
}
