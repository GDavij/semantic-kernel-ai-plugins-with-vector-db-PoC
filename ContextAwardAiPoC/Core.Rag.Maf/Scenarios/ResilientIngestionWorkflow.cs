using System.Diagnostics;
using Core.Rag.Domain;
using Core.Rag.Workflows;
using Infra.Observability;
using Microsoft.Agents.AI.Workflows;
using Polly;
using Polly.Retry;
using Polly.Timeout;

namespace Core.Rag.Maf.Scenarios;

/// <summary>Embedding as an awaitable service so retries and timeouts apply (the Agent Framework has no WithRetry/WithTimeout).</summary>
public interface IEmbeddingService
{
    ValueTask<float[]> EmbedAsync(string text, CancellationToken cancellationToken);
}

public sealed class EmbedderService(IEmbedder embedder) : IEmbeddingService
{
    public ValueTask<float[]> EmbedAsync(string text, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(embedder.Embed(text));
    }
}

public sealed class TransientEmbeddingException(string message) : Exception(message);

public enum IngestionStatus
{
    Ingested,
    Compensated
}

/// <summary>Scenario C3 output. <see cref="Attempts"/> counts embedding attempts across all chunks of the run.</summary>
public sealed record ResilientIngestionResult(IngestionStatus Status, string DocumentId, int Version, int ChunkCount, int Attempts, string? Reason);

public sealed record ResilienceSettings(int MaxRetryAttempts = 2, TimeSpan? RetryDelay = null, TimeSpan? Timeout = null);

public sealed record ChunkedDocument(IngestionRequest Request, int Version, int PreviousVersion, IReadOnlyList<string> Texts);

public sealed record EmbeddedDocument(IngestionRequest Request, int Version, int PreviousVersion, IReadOnlyList<DocumentChunk> Chunks, int Attempts);

public sealed record StagedDocument(IngestionRequest Request, int Version, int PreviousVersion, IReadOnlyList<DocumentChunk> Chunks, int Attempts);

public sealed record IngestionFailed(
    IngestionRequest Request, int Version, string Step, string Reason, int Attempts, IReadOnlyList<DocumentChunk> StagedChunks);

public static class ResilientIngestionIds
{
    public const string WorkflowName = "resilient-ingestion";
    public const string Chunk = "ingest-chunk";
    public const string Embed = "ingest-embed";
    public const string Upsert = "ingest-upsert";
    public const string Supersede = "ingest-supersede";
    public const string Compensate = "ingest-compensate";
}

internal static class IngestionSpans
{
    public static Activity? Step(string step)
    {
        var activity = RagTelemetry.Source.StartActivity("ingest.step");
        activity?.SetTag("step", step);
        return activity;
    }
}

[SendsMessage(typeof(ChunkedDocument))]
public sealed class ChunkExecutor(DocumentVersionLedger ledger, int wordsPerChunk = 40) : Executor<IngestionRequest>(ResilientIngestionIds.Chunk)
{
    public override async ValueTask HandleAsync(IngestionRequest message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        using var _ = IngestionSpans.Step("chunk");
        var key = DocumentVersionLedger.Key(message.TenantId, message.DocumentId);
        var previous = ledger.Committed(key);
        var version = ledger.Reserve(key);
        await context.SendMessageAsync(new ChunkedDocument(message, version, previous, DocumentChunker.Split(message.Text, wordsPerChunk)), cancellationToken: cancellationToken);
    }
}

/// <summary>Embeds every chunk through a retry (outer) + per-attempt timeout (inner) pipeline.</summary>
[SendsMessage(typeof(EmbeddedDocument))]
[SendsMessage(typeof(IngestionFailed))]
public sealed class EmbedExecutor(IEmbeddingService embeddings, ResilienceSettings settings, TimeProvider timeProvider)
    : Executor<ChunkedDocument>(ResilientIngestionIds.Embed)
{
    public override async ValueTask HandleAsync(ChunkedDocument message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        using var step = IngestionSpans.Step("embed");
        var attempts = 0;
        var pipeline = BuildPipeline(settings, timeProvider, onRetry: attempt => attempts = Math.Max(attempts, attempt));
        var chunks = new List<DocumentChunk>();
        try
        {
            var calls = 0;
            foreach (var (text, index) in message.Texts.Select((t, i) => (t, i)))
            {
                var embedding = await pipeline.ExecuteAsync(async token =>
                {
                    Interlocked.Increment(ref calls);
                    return await embeddings.EmbedAsync(text, token);
                }, cancellationToken);
                chunks.Add(DocumentChunker.Build(message.Request, message.Version, index, text, embedding, DocumentStatus.Superseded));
            }

            await context.SendMessageAsync(new EmbeddedDocument(message.Request, message.Version, message.PreviousVersion, chunks, calls), cancellationToken: cancellationToken);
        }
        catch (Exception e) when (e is TransientEmbeddingException or TimeoutRejectedException)
        {
            step?.SetTag("failed", true);
            await context.SendMessageAsync(new IngestionFailed(message.Request, message.Version, "embed", e.GetType().Name + ": " + e.Message, attempts + 1, []), cancellationToken: cancellationToken);
        }
    }

    internal static ResiliencePipeline BuildPipeline(ResilienceSettings settings, TimeProvider timeProvider, Action<int> onRetry) =>
        new ResiliencePipelineBuilder { TimeProvider = timeProvider }
            .AddRetry(new RetryStrategyOptions
            {
                MaxRetryAttempts = settings.MaxRetryAttempts,
                Delay = settings.RetryDelay ?? TimeSpan.Zero,
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = false,
                ShouldHandle = new PredicateBuilder().Handle<TransientEmbeddingException>().Handle<TimeoutRejectedException>(),
                OnRetry = args =>
                {
                    using var activity = RagTelemetry.Source.StartActivity("ingest.retry");
                    activity?.SetTag("attempt", args.AttemptNumber + 1);
                    onRetry(args.AttemptNumber + 1);
                    return default;
                }
            })
            .AddTimeout(new TimeoutStrategyOptions
            {
                Timeout = settings.Timeout ?? TimeSpan.FromSeconds(10),
                OnTimeout = _ =>
                {
                    using var activity = RagTelemetry.Source.StartActivity("ingest.timeout");
                    return default;
                }
            })
            .Build();
}

/// <summary>Stages the new version as superseded (invisible) chunks; nothing becomes visible before the supersede step.</summary>
[SendsMessage(typeof(StagedDocument))]
[SendsMessage(typeof(IngestionFailed))]
public sealed class UpsertExecutor(IKnowledgeStore store) : Executor<EmbeddedDocument>(ResilientIngestionIds.Upsert)
{
    public override async ValueTask HandleAsync(EmbeddedDocument message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        using var _ = IngestionSpans.Step("upsert");
        try
        {
            await store.UpsertChunksAsync(message.Chunks, cancellationToken);
            await context.SendMessageAsync(new StagedDocument(message.Request, message.Version, message.PreviousVersion, message.Chunks, message.Attempts), cancellationToken: cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await context.SendMessageAsync(new IngestionFailed(message.Request, message.Version, "upsert", e.GetType().Name + ": " + e.Message, message.Attempts, message.Chunks), cancellationToken: cancellationToken);
        }
    }
}

/// <summary>Activates the staged version, then supersedes the previous one; yields the successful result.</summary>
[SendsMessage(typeof(IngestionFailed))]
[YieldsOutput(typeof(ResilientIngestionResult))]
public sealed class SupersedeExecutor(IKnowledgeStore store, DocumentVersionLedger ledger) : Executor<StagedDocument>(ResilientIngestionIds.Supersede)
{
    public override async ValueTask HandleAsync(StagedDocument message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        using var _ = IngestionSpans.Step("supersede");
        try
        {
            var active = message.Chunks.Select(c => c with { Status = DocumentStatus.Active }).ToArray();
            await store.UpsertChunksAsync(active, cancellationToken);
            if (message.PreviousVersion > 0)
            {
                await store.SupersedeDocumentAsync(message.Request.TenantId, message.Request.DocumentId, message.PreviousVersion, cancellationToken);
            }

            ledger.Commit(DocumentVersionLedger.Key(message.Request.TenantId, message.Request.DocumentId), message.Version);
            await context.YieldOutputAsync(
                new ResilientIngestionResult(IngestionStatus.Ingested, message.Request.DocumentId, message.Version, message.Chunks.Count, message.Attempts, null), cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await context.SendMessageAsync(new IngestionFailed(message.Request, message.Version, "supersede", e.GetType().Name + ": " + e.Message, message.Attempts, message.Chunks), cancellationToken: cancellationToken);
        }
    }
}

/// <summary>Saga compensation: retire the new version (tombstone via supersede status) so the previous version stays the only active one.</summary>
[YieldsOutput(typeof(ResilientIngestionResult))]
public sealed class CompensateExecutor(IKnowledgeStore store) : Executor<IngestionFailed>(ResilientIngestionIds.Compensate)
{
    public override async ValueTask HandleAsync(IngestionFailed message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        using var activity = RagTelemetry.Source.StartActivity("ingest.compensate");
        activity?.SetTag("reason", message.Step);
        activity?.SetTag("version", message.Version);

        if (message.StagedChunks.Count > 0)
        {
            var retired = message.StagedChunks.Select(c => c with { Status = DocumentStatus.Superseded }).ToArray();
            await store.UpsertChunksAsync(retired, cancellationToken);
        }

        await context.YieldOutputAsync(
            new ResilientIngestionResult(IngestionStatus.Compensated, message.Request.DocumentId, message.Version, message.StagedChunks.Count, message.Attempts, message.Reason), cancellationToken);
    }
}

/// <summary>Scenario C3: chunk -> embed (retry + timeout) -> upsert -> supersede, with a compensation branch.</summary>
public sealed class ResilientIngestionWorkflow
{
    private readonly Workflow _workflow;

    public ResilientIngestionWorkflow(
        IKnowledgeStore store,
        IEmbeddingService embeddings,
        DocumentVersionLedger ledger,
        TimeProvider timeProvider,
        ResilienceSettings? settings = null,
        int wordsPerChunk = 40)
    {
        var chunk = new ChunkExecutor(ledger, wordsPerChunk);
        var embed = new EmbedExecutor(embeddings, settings ?? new ResilienceSettings(), timeProvider);
        var upsert = new UpsertExecutor(store);
        var supersede = new SupersedeExecutor(store, ledger);
        var compensate = new CompensateExecutor(store);

        _workflow = new WorkflowBuilder(chunk)
            .AddEdge(chunk, embed)
            .AddEdge<EmbeddedDocument>(embed, upsert, condition: m => m is not null)
            .AddEdge<IngestionFailed>(embed, compensate, condition: m => m is not null)
            .AddEdge<StagedDocument>(upsert, supersede, condition: m => m is not null)
            .AddEdge<IngestionFailed>(upsert, compensate, condition: m => m is not null)
            .AddEdge<IngestionFailed>(supersede, compensate, condition: m => m is not null)
            .WithOutputFrom(supersede, compensate)
            .WithName(ResilientIngestionIds.WorkflowName)
            .WithOpenTelemetry(activitySource: RagTelemetry.Source)
            .Build();
    }

    public async Task<ResilientIngestionResult> RunAsync(IngestionRequest request, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        await using var run = await InProcessExecution.RunStreamingAsync(_workflow, request, cancellationToken: cancellationToken);
        ResilientIngestionResult? result = null;
        await foreach (var workflowEvent in run.WatchStreamAsync(cancellationToken))
        {
            switch (workflowEvent)
            {
                case WorkflowOutputEvent output when output.Data is ResilientIngestionResult data:
                    result = data;
                    break;
                case WorkflowErrorEvent error:
                    throw new InvalidOperationException($"Workflow failed: {error.Data}");
            }
        }

        RagTelemetry.IngestionDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, new KeyValuePair<string, object?>("scenario", "resilient-ingestion"));
        return result ?? throw new InvalidOperationException("Workflow completed without output.");
    }
}
