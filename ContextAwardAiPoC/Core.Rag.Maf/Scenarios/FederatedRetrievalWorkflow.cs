using System.Diagnostics;
using Core.Rag.Domain;
using Core.Rag.Workflows;
using Infra.Observability;
using Microsoft.Agents.AI.Workflows;

namespace Core.Rag.Maf.Scenarios;

/// <summary>Scenario C1: the same query runs against N stores concurrently (fan-out), then a barrier (fan-in) fuses the rankings with RRF.</summary>
public sealed record StoreResult(string Store, IReadOnlyList<RetrievalResult> Results, int Leaked, bool Failed, string? Error);

public sealed record RankedChunk(RetrievalResult Result, double FusedScore);

public sealed record MergedResult(
    GroundedProposalRequest Request, IReadOnlyList<RankedChunk> Ranked, IReadOnlyList<string> FailedStores, int Leaks, IReadOnlyDictionary<string, int> HitsPerStore);

public sealed record FederatedResult(
    bool Refused, bool Degraded, IReadOnlyList<RankedChunk> Ranked, IReadOnlyList<ProvenanceCitation> Citations,
    IReadOnlyList<string> FailedStores, int Leaks, IReadOnlyDictionary<string, int> HitsPerStore);

public static class FederatedIds
{
    public const string WorkflowName = "federated-retrieval";
    public const string Query = "federated-query";
    public const string Merge = "federated-merge";
    public const string Output = "federated-output";
    public const string Refuse = "federated-refuse";

    public static string Store(string name) => $"retrieve-{name}";
}

[SendsMessage(typeof(GroundedProposalRequest))]
public sealed class FederatedQueryExecutor() : Executor<GroundedProposalRequest>(FederatedIds.Query)
{
    public override async ValueTask HandleAsync(GroundedProposalRequest message, IWorkflowContext context, CancellationToken cancellationToken = default) =>
        await context.SendMessageAsync(message, cancellationToken: cancellationToken);
}

/// <summary>One branch of the fan-out. It always sends a result, even on failure, otherwise the barrier would never close.</summary>
[SendsMessage(typeof(StoreResult))]
public sealed class StoreRetrieveExecutor : Executor<GroundedProposalRequest>
{
    private readonly string _storeName;
    private readonly ScopedRetrievalWorkflow _retrieval;

    public StoreRetrieveExecutor(string storeName, IKnowledgeStore store, IEmbedder embedder)
        : base(FederatedIds.Store(storeName))
    {
        _storeName = storeName;
        _retrieval = new ScopedRetrievalWorkflow(store, embedder);
    }

    public override async ValueTask HandleAsync(GroundedProposalRequest message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        using var activity = RagTelemetry.Source.StartActivity("federated.store");
        activity?.SetTag("store", _storeName);
        StoreResult result;
        try
        {
            var outcome = await _retrieval.RunAsync(message.Filter, message.Query, message.TopK, cancellationToken);
            result = new StoreResult(_storeName, outcome.Results, outcome.LeakedCount, Failed: false, Error: null);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            result = new StoreResult(_storeName, [], 0, Failed: true, Error: $"{e.GetType().Name}: {e.Message}");
        }

        activity?.SetTag("hits", result.Results.Count);
        activity?.SetTag("leaked", result.Leaked);
        await context.SendMessageAsync(result, cancellationToken: cancellationToken);
    }
}

/// <summary>Fan-in target. The barrier delivers one message per source in the same superstep, in any order; fusion is order-independent.</summary>
[SendsMessage(typeof(MergedResult))]
public sealed class MergeRrfExecutor : Executor<StoreResult>
{
    public const int DefaultK = 60;

    private readonly object _gate = new();
    private readonly List<StoreResult> _received = [];
    private readonly int _expected;
    private readonly int _k;
    private readonly GroundedProposalRequest _request;

    public MergeRrfExecutor(int expectedStores, GroundedProposalRequest request, int k = DefaultK)
        : base(FederatedIds.Merge)
    {
        _expected = expectedStores;
        _request = request;
        _k = k;
    }

    public override async ValueTask HandleAsync(StoreResult message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        StoreResult[]? complete = null;
        lock (_gate)
        {
            _received.Add(message);
            if (_received.Count == _expected)
            {
                complete = [.. _received.OrderBy(r => r.Store, StringComparer.Ordinal)];
            }
        }

        if (complete is null)
        {
            return;
        }

        using var activity = RagTelemetry.Source.StartActivity("federated.merge");
        activity?.SetTag("method", "rrf");
        activity?.SetTag("k", _k);
        await context.SendMessageAsync(Fuse(complete), cancellationToken: cancellationToken);
    }

    private MergedResult Fuse(IReadOnlyList<StoreResult> results)
    {
        var scores = new Dictionary<string, double>(StringComparer.Ordinal);
        var chunks = new Dictionary<string, RetrievalResult>(StringComparer.Ordinal);
        foreach (var store in results)
        {
            var ordered = store.Results.OrderByDescending(r => r.Score).ThenBy(r => r.Chunk.ChunkId, StringComparer.Ordinal).ToArray();
            for (var rank = 0; rank < ordered.Length; rank++)
            {
                var id = ordered[rank].Chunk.ChunkId;
                scores[id] = scores.GetValueOrDefault(id) + (1.0 / (_k + rank + 1));
                chunks.TryAdd(id, ordered[rank]);
            }
        }

        var ranked = scores
            .OrderByDescending(p => p.Value)
            .ThenBy(p => p.Key, StringComparer.Ordinal)
            .Take(_request.TopK)
            .Select(p => new RankedChunk(chunks[p.Key], p.Value))
            .ToArray();

        return new MergedResult(
            _request,
            ranked,
            [.. results.Where(r => r.Failed).Select(r => r.Store)],
            results.Sum(r => r.Leaked),
            results.ToDictionary(r => r.Store, r => r.Results.Count, StringComparer.Ordinal));
    }
}

[YieldsOutput(typeof(FederatedResult))]
public sealed class FederatedOutputExecutor() : Executor<MergedResult>(FederatedIds.Output)
{
    public override async ValueTask HandleAsync(MergedResult message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        var assembly = new ContextAssemblyWorkflow().Assemble([.. message.Ranked.Select(r => r.Result)], message.Request.MaxContextCharacters, minScore: 0);
        await context.YieldOutputAsync(
            new FederatedResult(false, message.FailedStores.Count > 0, message.Ranked, assembly.Citations, message.FailedStores, 0, message.HitsPerStore),
            cancellationToken);
    }
}

[YieldsOutput(typeof(FederatedResult))]
public sealed class FederatedRefuseExecutor() : Executor<MergedResult>(FederatedIds.Refuse)
{
    public override async ValueTask HandleAsync(MergedResult message, IWorkflowContext context, CancellationToken cancellationToken = default) =>
        await context.YieldOutputAsync(
            new FederatedResult(true, message.FailedStores.Count > 0, [], [], message.FailedStores, message.Leaks, message.HitsPerStore),
            cancellationToken);
}

public sealed class FederatedRetrievalWorkflow(IReadOnlyDictionary<string, IKnowledgeStore> stores, IEmbedder embedder)
{
    private Workflow Build(GroundedProposalRequest request)
    {
        var query = new FederatedQueryExecutor();
        var branches = stores.OrderBy(s => s.Key, StringComparer.Ordinal)
            .Select(s => new StoreRetrieveExecutor(s.Key, s.Value, embedder))
            .ToArray();
        var merge = new MergeRrfExecutor(branches.Length, request);
        var output = new FederatedOutputExecutor();
        var refuse = new FederatedRefuseExecutor();

        return new WorkflowBuilder(query)
            .AddFanOutEdge(query, [.. branches])
            .AddFanInBarrierEdge([.. branches], merge)
            .AddEdge<MergedResult>(merge, output, condition: m => m is { Leaks: 0 })
            .AddEdge<MergedResult>(merge, refuse, condition: m => m is { Leaks: > 0 })
            .WithOutputFrom(output, refuse)
            .WithName(FederatedIds.WorkflowName)
            .WithOpenTelemetry(activitySource: RagTelemetry.Source)
            .Build();
    }

    public async Task<FederatedResult> RunAsync(GroundedProposalRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var activity = RagTelemetry.Source.StartActivity("federated.run");
        activity?.SetTag("stores", stores.Count);
        var started = Stopwatch.GetTimestamp();
        await using var run = await InProcessExecution.RunStreamingAsync(Build(request), request, cancellationToken: cancellationToken);
        FederatedResult? result = null;
        await foreach (var workflowEvent in run.WatchStreamAsync(cancellationToken))
        {
            switch (workflowEvent)
            {
                case WorkflowOutputEvent output when output.Data is FederatedResult data:
                    result = data;
                    break;
                case WorkflowErrorEvent error:
                    throw new InvalidOperationException($"Workflow failed: {error.Data}");
            }
        }

        RagTelemetry.WorkflowDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, new KeyValuePair<string, object?>("scenario", "federated"));
        return result ?? throw new InvalidOperationException("Workflow completed without output.");
    }
}
