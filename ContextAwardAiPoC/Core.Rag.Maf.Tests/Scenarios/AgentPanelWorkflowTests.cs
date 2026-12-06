using Core.Rag.Application;
using Core.Rag.Domain;
using Core.Rag.Maf.Scenarios;
using Core.Rag.Workflows;

namespace Core.Rag.Maf.Tests.Scenarios;

public sealed class AgentPanelWorkflowTests
{
    private sealed record Panel(AgentPanelWorkflow Workflow, Dictionary<string, ScriptedChatClient> Models, PanelTools Tools, AuditLog Log, GoldenQuery Query);

    private static async Task<Panel> CreateAsync(
        Func<GoldenQuery, Dictionary<string, ScriptedChatClient>> scripts, int? turnLimit = null)
    {
        var (store, embedder, dataset) = await Harness.SeedAsync();
        var query = dataset.Queries[0];
        var log = new AuditLog();
        var tools = new PanelTools(
            new ScopedRetrievalWorkflow(store, embedder), query.Filter,
            new ProposalApprovalWorkflow(new ProposalPolicyValidator(), log, new FixedTimeProvider(), new SequentialIds("r").Next), "reviewer");
        var models = scripts(query);
        return new Panel(new AgentPanelWorkflow(models, tools, turnLimit), models, tools, log, query);
    }

    private static Dictionary<string, ScriptedChatClient> HappyPath(GoldenQuery query, IReadOnlyDictionary<string, object?>? searchArguments = null) => new()
    {
        [PanelAgents.Triage] = new([ScriptStep.Handoff(PanelAgents.Retrieval)]),
        [PanelAgents.Retrieval] = new([ScriptStep.Call("search_knowledge", searchArguments ?? new Dictionary<string, object?> { ["query"] = query.Text }), ScriptStep.Handoff(PanelAgents.Writer)]),
        [PanelAgents.Writer] = new([ScriptStep.Handoff(PanelAgents.Reviewer)]),
        [PanelAgents.Reviewer] = new([ScriptStep.Call("publish_proposal", new Dictionary<string, object?> { ["proposalId"] = "" }), ScriptStep.Say("Published.")])
    };

    [Fact]
    public async Task Run_ShouldHandOffInOrderAndPublish_WhenReviewerIsApproved()
    {
        // Arrange
        var panel = await CreateAsync(q => HappyPath(q));
        using var spans = new SpanCollector();

        // Act
        var result = await panel.Workflow.RunAsync("Summarize the policy.", _ => true, Harness.Token());

        // Assert
        Assert.Equal(
            [$"{PanelAgents.Triage}->{PanelAgents.Retrieval}", $"{PanelAgents.Retrieval}->{PanelAgents.Writer}", $"{PanelAgents.Writer}->{PanelAgents.Reviewer}"],
            result.Handoffs);
        Assert.True(result.Published);
        Assert.Equal(1, result.ApprovalsRequested);
        Assert.Single(panel.Log.Receipts);
        Assert.Equal("approved", panel.Log.Receipts[0].Decision);
        Assert.Equal(3, spans.Named("agent.handoff").Count);
        Assert.Contains(spans.Named("tool.call"), s => s.GetTagItem("tool")?.ToString() == "search_knowledge");
    }

    [Fact]
    public async Task Run_ShouldNeverExecutePublish_WhenApprovalIsDenied()
    {
        // Arrange
        var panel = await CreateAsync(q => HappyPath(q));

        // Act
        var result = await panel.Workflow.RunAsync("Summarize the policy.", _ => false, Harness.Token());

        // Assert
        Assert.Equal(1, result.ApprovalsRequested);
        Assert.False(result.Published);
        Assert.Equal(0, panel.Tools.Published);
        Assert.Empty(panel.Log.Receipts);
    }

    [Fact]
    public async Task Run_ShouldNeverReturnOtherTenantChunks_WhenModelAsksForAnotherTenant()
    {
        // Arrange: the scripted "model" passes a foreign tenant argument; the tool signature ignores it.
        var panel = await CreateAsync(q => HappyPath(q, new Dictionary<string, object?> { ["query"] = q.Text, ["tenantId"] = "tenant-1" }));

        // Act
        await panel.Workflow.RunAsync("Summarize the policy.", _ => true, Harness.Token());
        var published = panel.Log.Receipts;

        // Assert
        Assert.Single(published, r => r.Decision == "approved");
        var visible = await panel.Tools.SearchKnowledge(panel.Query.Text);
        Assert.DoesNotContain("tenant-1", visible, StringComparison.Ordinal);
        Assert.Contains("tenant-0", visible, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_ShouldStopAtTurnLimit_WhenAgentNeverHandsOff()
    {
        // Arrange: triage keeps talking and never hands off; autonomous mode must cut the loop.
        var panel = await CreateAsync(_ => new Dictionary<string, ScriptedChatClient>
        {
            [PanelAgents.Triage] = new(Enumerable.Repeat(ScriptStep.Say("Still thinking."), 50)),
            [PanelAgents.Retrieval] = new([]),
            [PanelAgents.Writer] = new([]),
            [PanelAgents.Reviewer] = new([])
        }, turnLimit: 3);

        // Act
        var result = await panel.Workflow.RunAsync("Summarize the policy.", _ => true, Harness.Token());

        // Assert
        Assert.True(result.HitTurnLimit);
        Assert.InRange(panel.Models[PanelAgents.Triage].Calls, 1, 4);
        Assert.Empty(panel.Log.Receipts);
    }

    [Fact]
    public async Task Run_ShouldEmitHandoffAndToolSpansWithTags_WhenReviewerIsApproved()
    {
        // Arrange
        var panel = await CreateAsync(q => HappyPath(q));
        using var spans = new SpanCollector();

        // Act
        await panel.Workflow.RunAsync("Summarize the policy.", _ => true, Harness.Token());

        // Assert
        var handoffs = spans.Named("agent.handoff").Select(s => $"{s.GetTagItem("from")}->{s.GetTagItem("to")}").ToArray();
        Assert.Equal(
            [$"{PanelAgents.Triage}->{PanelAgents.Retrieval}", $"{PanelAgents.Retrieval}->{PanelAgents.Writer}", $"{PanelAgents.Writer}->{PanelAgents.Reviewer}"],
            handoffs);
        var tools = spans.Named("tool.call").ToDictionary(s => s.GetTagItem("tool")!.ToString()!, s => s.GetTagItem("approved")?.ToString());
        Assert.Equal("not-required", tools["search_knowledge"]);
        Assert.Equal("True", tools["publish_proposal"]);
        foreach (var agent in PanelAgents.All)
        {
            Assert.Contains(spans.Spans, s => s.DisplayName.StartsWith($"invoke_agent {agent}", StringComparison.Ordinal));
        }

        Assert.Contains(spans.Spans, s => s.DisplayName == "execute_tool publish_proposal");
    }

    [Fact]
    public async Task Run_ShouldNotEmitPublishToolSpan_WhenApprovalIsDenied()
    {
        // Arrange
        var panel = await CreateAsync(q => HappyPath(q));
        using var spans = new SpanCollector();

        // Act
        await panel.Workflow.RunAsync("Summarize the policy.", _ => false, Harness.Token());

        // Assert
        Assert.DoesNotContain(spans.Named("tool.call"), s => s.GetTagItem("tool")?.ToString() == "publish_proposal");
        Assert.DoesNotContain(spans.Spans, s => s.DisplayName == "execute_tool publish_proposal");
    }
}
