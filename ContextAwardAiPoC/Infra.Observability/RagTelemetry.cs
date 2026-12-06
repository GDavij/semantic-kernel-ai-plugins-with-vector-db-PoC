using System.Diagnostics;
using System.Diagnostics.Metrics;
using Core.Rag.Domain;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Infra.Observability;

/// <summary>Spans and metrics shared by workflows and store adapters.</summary>
public static class RagTelemetry
{
    public const string SourceName = "Rag.Workflows";

    public static readonly ActivitySource Source = new(SourceName);
    private static readonly Meter Meter = new(SourceName);

    public static readonly Histogram<double> QueryDuration = Meter.CreateHistogram<double>("rag.query.duration", "s");
    public static readonly Histogram<double> IngestionDuration = Meter.CreateHistogram<double>("rag.ingestion.duration", "s");
    public static readonly Histogram<double> WorkflowDuration = Meter.CreateHistogram<double>("rag.workflow.duration", "s");
    public static readonly Counter<long> Tokens = Meter.CreateCounter<long>("rag.tokens");
    public static readonly Counter<double> EstimatedCost = Meter.CreateCounter<double>("rag.estimated.cost");
    public static readonly Counter<long> Validation = Meter.CreateCounter<long>("rag.validation");
    public static readonly Counter<long> TenantLeakChecks = Meter.CreateCounter<long>("rag.tenant.leak.checks");

    /// <summary>Configures OTLP export for traces and metrics when an endpoint is supplied.</summary>
    public static IDisposable StartExporters(string serviceName, Uri? otlpEndpoint)
    {
        var resource = ResourceBuilder.CreateDefault().AddService(serviceName);
        var tracer = Sdk.CreateTracerProviderBuilder().SetResourceBuilder(resource).AddSource(SourceName);
        var meter = Sdk.CreateMeterProviderBuilder().SetResourceBuilder(resource).AddMeter(SourceName);
        if (otlpEndpoint is not null)
        {
            tracer.AddOtlpExporter(o => o.Endpoint = otlpEndpoint);
            meter.AddOtlpExporter((o, reader) =>
            {
                o.Endpoint = otlpEndpoint;
                reader.PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds = 2000;
            });
        }

        return new CompositeDisposable(tracer.Build(), meter.Build());
    }

    private sealed class CompositeDisposable(params IDisposable[] items) : IDisposable
    {
        public void Dispose()
        {
            foreach (var item in items)
            {
                item.Dispose();
            }
        }
    }
}

/// <summary>Decorator emitting <c>rag.retrieve</c>/<c>rag.filter</c> spans and latency metrics per store backend.</summary>
public sealed class InstrumentedKnowledgeStore(IKnowledgeStore inner, string storeName) : IKnowledgeStore
{
    public async Task UpsertChunksAsync(IReadOnlyList<DocumentChunk> chunks, CancellationToken cancellationToken)
    {
        using var activity = RagTelemetry.Source.StartActivity("rag.ingest");
        activity?.SetTag("store", storeName);
        var started = Stopwatch.GetTimestamp();
        await inner.UpsertChunksAsync(chunks, cancellationToken);
        RagTelemetry.IngestionDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, new KeyValuePair<string, object?>("store", storeName));
    }

    public Task SupersedeDocumentAsync(string tenantId, string documentId, int upToVersion, CancellationToken cancellationToken) =>
        inner.SupersedeDocumentAsync(tenantId, documentId, upToVersion, cancellationToken);

    public async Task<IReadOnlyList<RetrievalResult>> SearchHybridAsync(
        RetrievalFilter filter, string queryText, float[] queryEmbedding, int topK, CancellationToken cancellationToken)
    {
        using var activity = RagTelemetry.Source.StartActivity("rag.retrieve");
        activity?.SetTag("store", storeName);
        var started = Stopwatch.GetTimestamp();
        var results = await inner.SearchHybridAsync(filter, queryText, queryEmbedding, topK, cancellationToken);
        RagTelemetry.QueryDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, new KeyValuePair<string, object?>("store", storeName));

        using var filterActivity = RagTelemetry.Source.StartActivity("rag.filter");
        var leaked = results.Count(r => r.Chunk.TenantId != filter.TenantId);
        filterActivity?.SetTag("store", storeName);
        filterActivity?.SetTag("leaked", leaked);
        RagTelemetry.TenantLeakChecks.Add(1, new KeyValuePair<string, object?>("store", storeName), new KeyValuePair<string, object?>("leaked", leaked > 0));
        return results;
    }

    public Task DeleteByTenantAsync(string tenantId, CancellationToken cancellationToken) =>
        inner.DeleteByTenantAsync(tenantId, cancellationToken);
}
