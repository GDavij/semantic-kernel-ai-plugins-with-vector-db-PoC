using System.IO.Pipelines;
using Core.Rag.Domain;
using Core.Rag.Workflows;
using Infra.Observability;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Core.Rag.Maf.Scenarios;

/// <summary>
/// Scenario C6: retrieval exposed as a read-only MCP tool. The tenant comes from the session filter given to the server, never from
/// tool arguments, so a client that sends a <c>tenantId</c> argument cannot widen its access.
/// </summary>
public sealed class McpRetrievalSession : IAsyncDisposable
{
    private readonly McpServer _server;
    private readonly Task _serverRun;

    private McpRetrievalSession(McpServer server, Task serverRun, McpClient client)
    {
        _server = server;
        _serverRun = serverRun;
        Client = client;
    }

    public McpClient Client { get; }

    /// <summary>Starts the server and a connected client over in-memory pipes (no process, no network).</summary>
    public static async Task<McpRetrievalSession> StartAsync(ScopedRetrievalWorkflow retrieval, RetrievalFilter sessionFilter, int topK, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(retrieval);
        ArgumentNullException.ThrowIfNull(sessionFilter);

        var search = McpServerTool.Create(
            async (string query, CancellationToken token) =>
            {
                using var activity = RagTelemetry.Source.StartActivity("mcp.tool.call");
                activity?.SetTag("tool", "search_knowledge");
                activity?.SetTag("tenant", sessionFilter.TenantId);
                var outcome = await retrieval.RunAsync(sessionFilter, query, topK, token);
                return string.Join(" | ", outcome.Results.Select(r => $"[{r.Chunk.DocumentId}@v{r.Chunk.Version}#{r.Chunk.ChunkIndex}] {r.Chunk.Text}"));
            },
            new McpServerToolCreateOptions
            {
                Name = "search_knowledge",
                Description = "Search the knowledge base of the current session tenant (read-only).",
                ReadOnly = true,
                Idempotent = true
            });

        Pipe clientToServer = new(), serverToClient = new();
        var server = McpServer.Create(
            new StreamServerTransport(clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream()),
            new McpServerOptions { ToolCollection = [search] });
        var run = server.RunAsync(cancellationToken);
        var client = await McpClient.CreateAsync(
            new StreamClientTransport(clientToServer.Writer.AsStream(), serverToClient.Reader.AsStream()),
            cancellationToken: cancellationToken);
        return new McpRetrievalSession(server, run, client);
    }

    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync();
        await _server.DisposeAsync();
        try
        {
            await _serverRun;
        }
        catch (OperationCanceledException)
        {
            // Expected when the transport closes.
        }
    }
}
