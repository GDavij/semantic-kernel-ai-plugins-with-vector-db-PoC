using System.Collections.Concurrent;
using System.Diagnostics;
using Core.Rag.Application;
using Core.Rag.Domain;
using Core.Rag.Workflows;
using Infra.Observability;

namespace Core.Rag.Maf.Tests.Scenarios;

internal sealed class FixedTimeProvider : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
}

/// <summary>Deterministic id generator (G5): ids are a counter, never a GUID.</summary>
internal sealed class SequentialIds(string prefix)
{
    private int _next;

    public string Next() => $"{prefix}-{Interlocked.Increment(ref _next):D4}";
}

internal static class Harness
{
    public static async Task<(InMemoryKnowledgeStore Store, DeterministicEmbedder Embedder, GoldenDataset Dataset)> SeedAsync(int tenants = 2, int documentsPerTopic = 3)
    {
        var store = new InMemoryKnowledgeStore();
        var embedder = new DeterministicEmbedder();
        var dataset = GoldenDatasetFactory.Create(tenants, documentsPerTopic);
        var ingestion = new IncrementalIngestionWorkflow(store, embedder);
        foreach (var document in dataset.Documents)
        {
            await ingestion.IngestAsync(document, CancellationToken.None);
        }

        return (store, embedder, dataset);
    }

    public static GroundedProposalRequest Request(GoldenQuery query, double minScore = 0.2, string actor = "reviewer") =>
        new(query.Filter, query.Text, TopK: 5, MaxContextCharacters: 1500, MinScore: minScore, Actor: actor, HumanDecision: null);

    /// <summary>Every workflow test is bounded so a stuck workflow fails fast instead of hanging CI.</summary>
    public static CancellationToken Token() => new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token;

    public static DirectoryInfo TempDirectory() =>
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"mem213-{Guid.NewGuid():N}"));
}

/// <summary>Collects spans from the shared <see cref="RagTelemetry.Source"/> for assertions.</summary>
internal sealed class SpanCollector : IDisposable
{
    private readonly ActivityListener _listener;
    private readonly ConcurrentQueue<Activity> _spans = new();

    public SpanCollector()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == RagTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = _spans.Enqueue
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public IReadOnlyList<Activity> Spans => [.. _spans];

    public IReadOnlyList<Activity> Named(string name) => [.. _spans.Where(a => a.OperationName == name)];

    public void Dispose() => _listener.Dispose();
}
