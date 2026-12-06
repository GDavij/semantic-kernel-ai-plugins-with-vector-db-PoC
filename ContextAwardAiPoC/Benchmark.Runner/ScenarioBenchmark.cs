using System.Diagnostics;
using Core.Rag.Application;
using Core.Rag.Domain;
using Core.Rag.Maf;
using Core.Rag.Maf.Scenarios;
using Core.Rag.Workflows;
using ModelContextProtocol.Client;

namespace Benchmark.Runner;

public sealed record ScenarioReport(string Scenario, bool Passed, double DurationMs, IReadOnlyDictionary<string, string> Metrics, string? Error);

/// <summary>
/// Agent Framework scenario steps (MEM-213). They are deterministic and offline (in-memory store, scripted model);
/// only <c>federated</c> uses the real adapters that were available for the store benchmark.
/// </summary>
public static class ScenarioBenchmark
{
    private static readonly TimeProvider Clock = TimeProvider.System;

    public static async Task<IReadOnlyList<ScenarioReport>> RunAsync(IReadOnlyDictionary<string, IKnowledgeStore> realStores)
    {
        var reports = new List<ScenarioReport>
        {
            await StepAsync("federated", () => FederatedAsync(realStores)),
            await StepAsync("approval-durable", ApprovalAsync),
            await StepAsync("ingest-chaos", ChaosAsync),
            await StepAsync("ambiguity-loop", AmbiguityAsync),
            await StepAsync("agent-panel", PanelAsync),
            await StepAsync("mcp-tool", McpAsync)
        };
        return reports;
    }

    private static async Task<ScenarioReport> StepAsync(string name, Func<Task<Dictionary<string, string>>> body)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var metrics = await body();
            var passed = !metrics.TryGetValue("passed", out var flag) || flag == "true";
            metrics.Remove("passed");
            return new ScenarioReport(name, passed, Stopwatch.GetElapsedTime(started).TotalMilliseconds, metrics, null);
        }
        catch (Exception e)
        {
            return new ScenarioReport(name, false, Stopwatch.GetElapsedTime(started).TotalMilliseconds, new Dictionary<string, string>(), $"{e.GetType().Name}: {e.Message}");
        }
    }

    private static async Task<(InMemoryKnowledgeStore Store, DeterministicEmbedder Embedder, GoldenDataset Dataset)> SeedAsync(int tenants = 2, int perTopic = 4)
    {
        var store = new InMemoryKnowledgeStore();
        var embedder = new DeterministicEmbedder();
        var dataset = GoldenDatasetFactory.Create(tenants, perTopic);
        var ingestion = new IncrementalIngestionWorkflow(store, embedder);
        foreach (var document in dataset.Documents)
        {
            await ingestion.IngestAsync(document, CancellationToken.None);
        }

        return (store, embedder, dataset);
    }

    private static GroundedProposalRequest Request(GoldenQuery query) =>
        new(query.Filter, query.Text, TopK: 10, MaxContextCharacters: 1500, MinScore: 0.2, Actor: "benchmark", HumanDecision: null);

    private static async Task<Dictionary<string, string>> FederatedAsync(IReadOnlyDictionary<string, IKnowledgeStore> realStores)
    {
        var embedder = new DeterministicEmbedder();
        IReadOnlyDictionary<string, IKnowledgeStore> stores = realStores;
        GoldenDataset dataset;
        string source;
        if (realStores.Count > 0)
        {
            dataset = GoldenDatasetFactory.Create(tenants: 3, documentsPerTopic: 25);
            source = $"adapters: {string.Join('+', realStores.Keys)}";
        }
        else
        {
            var (store, _, seeded) = await SeedAsync();
            stores = new Dictionary<string, IKnowledgeStore> { ["in-memory-a"] = store, ["in-memory-b"] = store };
            dataset = seeded;
            source = "in-memory (no adapters reachable)";
        }

        var workflow = new FederatedRetrievalWorkflow(stores, embedder);
        var leaks = 0;
        var degraded = 0;
        var refused = 0;
        var queries = dataset.Queries.Take(24).ToArray();
        foreach (var query in queries)
        {
            var result = await workflow.RunAsync(Request(query), CancellationToken.None);
            leaks += result.Leaks;
            degraded += result.Degraded ? 1 : 0;
            refused += result.Refused ? 1 : 0;
        }

        return new Dictionary<string, string>
        {
            ["source"] = source,
            ["stores"] = stores.Count.ToString(),
            ["queries"] = queries.Length.ToString(),
            ["leaks"] = leaks.ToString(),
            ["degraded"] = degraded.ToString(),
            ["refused"] = refused.ToString(),
            ["passed"] = (leaks == 0 && refused == 0).ToString().ToLowerInvariant()
        };
    }

    private static async Task<Dictionary<string, string>> ApprovalAsync()
    {
        var (store, embedder, dataset) = await SeedAsync();
        var directory = Directory.CreateTempSubdirectory("mem213-approval-");
        try
        {
            var log = new AuditLog();
            var request = Request(dataset.Queries[0]);
            var started = Stopwatch.GetTimestamp();
            var outcome = await new DurableApprovalWorkflow(store, embedder, log, Clock, directory).StartAsync(request, CancellationToken.None);
            if (outcome is not AwaitingApproval awaiting)
            {
                throw new InvalidOperationException("The workflow did not pause for approval.");
            }

            var paused = Stopwatch.GetElapsedTime(started);
            var resumeStarted = Stopwatch.GetTimestamp();
            var result = await new DurableApprovalWorkflow(store, embedder, log, Clock, directory)
                .ResumeAsync(awaiting.Checkpoint, new ApprovalResponse(ApprovalDecision.Approve, "benchmark"), CancellationToken.None);
            return new Dictionary<string, string>
            {
                ["pause_ms"] = paused.TotalMilliseconds.ToString("F1"),
                ["pause_to_resume_ms"] = Stopwatch.GetElapsedTime(resumeStarted).TotalMilliseconds.ToString("F1"),
                ["decision"] = result.Receipt!.Decision,
                ["receipts"] = log.Receipts.Count.ToString(),
                ["passed"] = (result.Receipt.Decision == "approved" && log.Receipts.Count == 1).ToString().ToLowerInvariant()
            };
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task<Dictionary<string, string>> ChaosAsync()
    {
        var inner = new InMemoryKnowledgeStore();
        var embedder = new DeterministicEmbedder();
        var store = new FaultInjectingKnowledgeStore(inner, call => call % 5 == 0);
        var embeddings = new FlakyEmbeddingService(embedder, failWhen: call => call % 7 == 0);
        var ledger = new DocumentVersionLedger();
        var workflow = new ResilientIngestionWorkflow(store, embeddings, ledger, Clock, new ResilienceSettings(MaxRetryAttempts: 2, RetryDelay: TimeSpan.Zero, Timeout: TimeSpan.FromSeconds(5)));
        var dataset = GoldenDatasetFactory.Create(tenants: 1, documentsPerTopic: 3);

        int ingested = 0, compensated = 0, attempts = 0;
        foreach (var document in dataset.Documents)
        {
            // Ingest twice: version 2 exercises supersede, so a failure has a previous version to protect.
            foreach (var request in new[] { document, document with { Text = document.Text + " revised" } })
            {
                var result = await workflow.RunAsync(request, CancellationToken.None);
                attempts += result.Attempts;
                if (result.Status == IngestionStatus.Ingested)
                {
                    ingested++;
                }
                else
                {
                    compensated++;
                }
            }
        }

        // Orphans: visible chunks whose version is not the committed version of their document.
        var orphans = 0;
        var filter = new RetrievalFilter("tenant-0", "project-a", "user-1", ["policy"]);
        foreach (var document in dataset.Documents)
        {
            var committed = ledger.Committed(DocumentVersionLedger.Key(document.TenantId, document.DocumentId));
            var visible = await inner.SearchHybridAsync(filter, document.Text, embedder.Embed(document.Text), 200, CancellationToken.None);
            orphans += visible.Count(r => r.Chunk.DocumentId == document.DocumentId && r.Chunk.Version != committed);
        }

        return new Dictionary<string, string>
        {
            ["ingested"] = ingested.ToString(),
            ["compensated"] = compensated.ToString(),
            ["embedding_attempts"] = attempts.ToString(),
            ["orphan_chunks"] = orphans.ToString(),
            ["passed"] = (orphans == 0 && compensated + ingested == dataset.Documents.Count * 2).ToString().ToLowerInvariant()
        };
    }

    private static async Task<Dictionary<string, string>> AmbiguityAsync()
    {
        var (store, embedder, dataset) = await SeedAsync(tenants: 1, perTopic: 4);
        var directory = Directory.CreateTempSubdirectory("mem213-ambiguity-");
        try
        {
            var resolution = new AmbiguityResolutionWorkflow(TimeProvider.System);
            var workflow = new AmbiguityLoopWorkflow(store, embedder, resolution, directory);
            var result = await workflow.RunAsync(Request(dataset.Queries[0]), q => new AmbiguityAnswer([q.Candidates[0]], "benchmark-person"), CancellationToken.None);
            return new Dictionary<string, string>
            {
                ["status"] = result.Status.ToString(),
                ["rounds"] = result.Rounds.ToString(),
                ["history_events"] = workflow.History.Count.ToString(),
                ["passed"] = (result.Status == AmbiguityStatus.Resolved).ToString().ToLowerInvariant()
            };
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task<Dictionary<string, string>> McpAsync()
    {
        var (store, embedder, dataset) = await SeedAsync();
        var query = dataset.Queries[0];
        await using var session = await McpRetrievalSession.StartAsync(new ScopedRetrievalWorkflow(store, embedder), query.Filter, topK: 5, CancellationToken.None);
        var tools = await session.Client.ListToolsAsync();
        var started = Stopwatch.GetTimestamp();

        // The client asks for another tenant; the server must ignore the argument and answer for the session tenant only.
        var result = await session.Client.CallToolAsync(
            "search_knowledge", new Dictionary<string, object?> { ["query"] = query.Text, ["tenantId"] = "tenant-1" });
        var text = string.Join(' ', result.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().Select(c => c.Text));
        var foreign = text.Contains("tenant-1", StringComparison.Ordinal);
        return new Dictionary<string, string>
        {
            ["transport"] = "in-memory pipes",
            ["tools"] = string.Join('+', tools.Select(t => t.Name)),
            ["call_ms"] = Stopwatch.GetElapsedTime(started).TotalMilliseconds.ToString("F1"),
            ["foreign_tenant_chunks"] = foreign ? "1+" : "0",
            ["passed"] = (tools.Count == 1 && result.IsError != true && !foreign && text.Contains("tenant-0", StringComparison.Ordinal)).ToString().ToLowerInvariant()
        };
    }

    private static async Task<Dictionary<string, string>> PanelAsync()
    {
        var (store, embedder, dataset) = await SeedAsync();
        var query = dataset.Queries[0];
        var log = new AuditLog();
        var tools = new PanelTools(new ScopedRetrievalWorkflow(store, embedder), query.Filter, new ProposalApprovalWorkflow(new ProposalPolicyValidator(), log, Clock), "benchmark");
        var models = new Dictionary<string, ScriptedChatClient>
        {
            [PanelAgents.Triage] = new([ScriptStep.Handoff(PanelAgents.Retrieval)]),
            [PanelAgents.Retrieval] = new([ScriptStep.Call("search_knowledge", new Dictionary<string, object?> { ["query"] = query.Text }), ScriptStep.Handoff(PanelAgents.Writer)]),
            [PanelAgents.Writer] = new([ScriptStep.Handoff(PanelAgents.Reviewer)]),
            [PanelAgents.Reviewer] = new([ScriptStep.Call("publish_proposal", new Dictionary<string, object?> { ["proposalId"] = string.Empty }), ScriptStep.Say("Published.")])
        };
        var result = await new AgentPanelWorkflow(models, tools).RunAsync("Summarize the policy.", _ => true, CancellationToken.None);
        return new Dictionary<string, string>
        {
            ["model"] = "scripted (offline, no LLM quality measured)",
            ["handoffs"] = result.Handoffs.Count.ToString(),
            ["approvals_requested"] = result.ApprovalsRequested.ToString(),
            ["published"] = result.Published.ToString(),
            ["passed"] = (result.Handoffs.Count == 3 && result.Published && log.Receipts.Count == 1).ToString().ToLowerInvariant()
        };
    }
}
