using Core.Rag.Application;
using Core.Rag.Domain;
using Core.Rag.Maf.Scenarios;
using Core.Rag.Workflows;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using ModelContextProtocol;
using ModelContextProtocol.Client;

namespace Core.Rag.Maf.Tests.Scenarios;

public sealed class McpRetrievalTests
{
    private static async Task<(McpRetrievalSession Session, GoldenQuery Query)> StartAsync()
    {
        var (store, embedder, dataset) = await Harness.SeedAsync();
        var query = dataset.Queries[0];
        var session = await McpRetrievalSession.StartAsync(new ScopedRetrievalWorkflow(store, embedder), query.Filter, topK: 5, Harness.Token());
        return (session, query);
    }

    [Fact]
    public async Task ListTools_ShouldExposeOnlyReadOnlySearch_WhenServerStarts()
    {
        // Arrange
        var (session, _) = await StartAsync();
        await using var _ = session;

        // Act
        var tools = await session.Client.ListToolsAsync(cancellationToken: Harness.Token());

        // Assert
        var tool = Assert.Single(tools);
        Assert.Equal("search_knowledge", tool.Name);
        Assert.True(tool.ProtocolTool.Annotations?.ReadOnlyHint);
    }

    [Fact]
    public async Task CallTool_ShouldIgnoreTenantArgument_WhenClientAsksForAnotherTenant()
    {
        // Arrange
        var (session, query) = await StartAsync();
        await using var _ = session;
        using var spans = new SpanCollector();

        // Act
        var result = await session.Client.CallToolAsync(
            "search_knowledge", new Dictionary<string, object?> { ["query"] = query.Text, ["tenantId"] = "tenant-1" }, cancellationToken: Harness.Token());

        // Assert
        var text = string.Join(' ', result.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().Select(c => c.Text));
        Assert.NotEqual(true, result.IsError);
        Assert.Contains("tenant-0", text, StringComparison.Ordinal);
        Assert.DoesNotContain("tenant-1", text, StringComparison.Ordinal);
        Assert.Contains(spans.Named("mcp.tool.call"), s => s.GetTagItem("tenant")?.ToString() == "tenant-0");
    }

    [Fact]
    public async Task CallTool_ShouldFail_WhenRequiredArgumentIsMissing()
    {
        // Arrange
        var (session, _) = await StartAsync();
        await using var _ = session;

        // Act
        var act = async () =>
        {
            var result = await session.Client.CallToolAsync("search_knowledge", new Dictionary<string, object?>(), cancellationToken: Harness.Token());
            if (result.IsError == true)
            {
                throw new McpException("tool reported an error");
            }
        };

        // Assert
        await Assert.ThrowsAsync<McpException>(act);
    }

    [Fact]
    public async Task Agent_ShouldUseMcpToolAsAiFunction_WhenModelCallsIt()
    {
        // Arrange
        var (session, query) = await StartAsync();
        await using var _ = session;
        var tools = await session.Client.ListToolsAsync(cancellationToken: Harness.Token());
        var model = new ScriptedChatClient([ScriptStep.Call("search_knowledge", new Dictionary<string, object?> { ["query"] = query.Text }), ScriptStep.Say("Found it.")]);
        var agent = new ChatClientAgent(model, new ChatClientAgentOptions
        {
            Id = "mcp_agent",
            Name = "mcp_agent",
            ChatOptions = new ChatOptions { Instructions = "Answer from the knowledge base.", Tools = [.. tools] }
        });

        // Act
        var response = await agent.RunAsync("What is the policy?", cancellationToken: Harness.Token());

        // Assert
        Assert.Equal("Found it.", response.Text);
        Assert.Equal(2, model.Calls);
    }

    [Fact]
    public async Task CallTool_ShouldEmitSpanWithToolAndTenantTags_WhenSearchRuns()
    {
        // Arrange
        var (session, query) = await StartAsync();
        await using var _ = session;
        using var spans = new SpanCollector();

        // Act
        await session.Client.CallToolAsync("search_knowledge", new Dictionary<string, object?> { ["query"] = query.Text }, cancellationToken: Harness.Token());

        // Assert
        var span = Assert.Single(spans.Named("mcp.tool.call"));
        Assert.Equal("search_knowledge", span.GetTagItem("tool"));
        Assert.Equal(query.Filter.TenantId, span.GetTagItem("tenant"));
    }
}
