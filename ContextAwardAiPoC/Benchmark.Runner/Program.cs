using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Benchmark.Runner;
using Core.Rag.Application;
using Core.Rag.Domain;
using Core.Rag.Workflows;
using Infra.Observability;
using Infra.Stores;
using Npgsql;
using Pgvector.Npgsql;
using StackExchange.Redis;

// Tier 2 benchmark: deterministic golden dataset against real stores. Tier 1 and Tier 3 are reported elsewhere.
var options = BenchmarkOptions.FromEnvironment(args);
var endpoint = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT");
using var telemetry = RagTelemetry.StartExporters("rag-benchmark", endpoint is null ? null : new Uri(endpoint));

var dataset = GoldenDatasetFactory.Create(options.Tenants, options.DocumentsPerTopic);
var embedder = new DeterministicEmbedder();
var reports = new List<StoreReport>();
var liveStores = new Dictionary<string, IKnowledgeStore>(StringComparer.Ordinal);
var disposables = new List<IAsyncDisposable>();

foreach (var name in options.Stores.Where(n => n.Length > 0))
{
    try
    {
        var (store, dispose) = await StoreFactory.CreateAsync(name, options, CancellationToken.None);
        disposables.Add(dispose);
        var instrumented = new InstrumentedKnowledgeStore(store, name);
        reports.Add(await StoreBenchmark.RunAsync(name, instrumented, embedder, dataset, options));
        liveStores[name] = instrumented;
    }
    catch (Exception e)
    {
        Console.Error.WriteLine($"[{name}] FAILED: {e.GetType().Name}: {e.Message}");
        reports.Add(StoreReport.Failed(name, $"{e.GetType().Name}: {e.Message}"));
    }
}

// MEM-213: Agent Framework scenario steps. Deterministic and offline except the federated step, which reuses the live adapters.
var scenarios = options.RunScenarios ? await ScenarioBenchmark.RunAsync(liveStores) : [];
foreach (var disposable in disposables)
{
    await disposable.DisposeAsync();
}

var report = new BenchmarkReport(
    Tier: "tier2-deterministic-integration",
    Note: "Deterministic embedder and synthetic dataset; no LLM quality is included or summed. Shared hardware: values are indicative.",
    Environment: new { Runtime = Environment.Version.ToString(), Os = System.Runtime.InteropServices.RuntimeInformation.OSDescription, Cpus = Environment.ProcessorCount },
    Parameters: options,
    Stores: reports,
    Scenarios: scenarios);

Directory.CreateDirectory(options.OutputDirectory);
await File.WriteAllTextAsync(Path.Combine(options.OutputDirectory, "report.json"),
    JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
var markdown = MarkdownReport.Render(report);
await File.WriteAllTextAsync(Path.Combine(options.OutputDirectory, "report.md"), markdown);
Console.WriteLine(markdown);
return reports.Any(r => r.Error is not null) || scenarios.Any(r => !r.Passed) ? 1 : 0;

namespace Benchmark.Runner
{
    public sealed record BenchmarkOptions(
        IReadOnlyList<string> Stores, int Tenants, int DocumentsPerTopic, int Warmup, int Repetitions, int TopK,
        string OutputDirectory, string PostgresConnection, string QdrantUrl, string WeaviateUrl, string RedisConnection, bool RunScenarios = true)
    {
        public static BenchmarkOptions FromEnvironment(string[] args)
        {
            static string Env(string key, string fallback) => Environment.GetEnvironmentVariable(key) ?? fallback;
            var stores = (args.Length > 0 ? args[0] : "pgvector,qdrant,weaviate,redis").Split(',');
            return new BenchmarkOptions(
                stores, int.Parse(Env("BENCH_TENANTS", "3")), int.Parse(Env("BENCH_DOCS_PER_TOPIC", "25")),
                int.Parse(Env("BENCH_WARMUP", "20")), int.Parse(Env("BENCH_REPETITIONS", "5")), int.Parse(Env("BENCH_TOPK", "10")),
                Env("BENCH_OUTPUT", "benchmark-results"),
                Env("BENCH_PG", "Host=localhost;Port=15432;Username=bench;Password=bench-local-only;Database=bench"),
                Env("BENCH_QDRANT", "http://localhost:16333/"), Env("BENCH_WEAVIATE", "http://localhost:18080/"),
                Env("BENCH_REDIS", "localhost:16379"),
                !string.Equals(Env("BENCH_SCENARIOS", "true"), "false", StringComparison.OrdinalIgnoreCase));
        }
    }

    public sealed record LatencyStats(double P50Ms, double P95Ms, double P99Ms);

    public sealed record StoreReport(
        string Store, string? Error, int Documents, int Chunks, double IngestDocsPerSecond, double IngestChunksPerSecond,
        LatencyStats? VectorOnly, LatencyStats? ScopedHybrid, double RecallAtK, double PrecisionAtK, double Mrr,
        int TenantLeaks, int PrivateLeaks, bool SupersedeVisibilityConsistent)
    {
        public static StoreReport Failed(string store, string error) =>
            new(store, error, 0, 0, 0, 0, null, null, 0, 0, 0, 0, 0, false);
    }

    public sealed record BenchmarkReport(string Tier, string Note, object Environment, BenchmarkOptions Parameters, IReadOnlyList<StoreReport> Stores, IReadOnlyList<ScenarioReport> Scenarios);

    public static class StoreFactory
    {
        public static async Task<(IKnowledgeStore Store, IAsyncDisposable Dispose)> CreateAsync(string name, BenchmarkOptions o, CancellationToken ct)
        {
            switch (name)
            {
                case "pgvector":
                {
                    var builder = new NpgsqlDataSourceBuilder(o.PostgresConnection);
                    builder.UseVector();
                    var source = builder.Build();
                    var store = new PgVectorKnowledgeStore(source);
                    await store.InitializeAsync(ct);
                    return (store, source);
                }
                case "qdrant":
                {
                    var http = new HttpClient { BaseAddress = new Uri(o.QdrantUrl) };
                    var store = new QdrantKnowledgeStore(http);
                    await store.InitializeAsync(ct);
                    return (store, new Disposer(http.Dispose));
                }
                case "weaviate":
                {
                    var http = new HttpClient { BaseAddress = new Uri(o.WeaviateUrl) };
                    var store = new WeaviateKnowledgeStore(http);
                    await store.InitializeAsync(ct);
                    return (store, new Disposer(http.Dispose));
                }
                case "redis":
                {
                    var redisOptions = ConfigurationOptions.Parse(o.RedisConnection);
                    redisOptions.Protocol = RedisProtocol.Resp2; // FT.SEARCH reply shape is array-based in RESP2
                    var mux = await ConnectionMultiplexer.ConnectAsync(redisOptions);
                    var store = new RedisKnowledgeStore(mux);
                    await store.InitializeAsync(ct);
                    return (store, mux);
                }
                default:
                    throw new ArgumentException($"Unknown store '{name}'.");
            }
        }

        private sealed class Disposer(Action dispose) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    public static class StoreBenchmark
    {
        public static async Task<StoreReport> RunAsync(
            string name, IKnowledgeStore store, DeterministicEmbedder embedder, GoldenDataset dataset, BenchmarkOptions o)
        {
            var ct = CancellationToken.None;
            for (var t = 0; t < o.Tenants; t++)
            {
                await store.DeleteByTenantAsync($"tenant-{t}", ct);
            }

            await store.DeleteByTenantAsync("tenant-extra", ct);

            // Ingestion (timed). The ingestion workflow also performs version/supersede bookkeeping.
            var ingestion = new IncrementalIngestionWorkflow(store, embedder);
            var chunks = 0;
            var watch = Stopwatch.StartNew();
            foreach (var document in dataset.Documents)
            {
                chunks += (await ingestion.IngestAsync(document, ct)).ChunkCount;
            }

            watch.Stop();
            await Task.Delay(500, ct); // allow eventually consistent stores to flush

            var vectorOnly = await TimeQueriesAsync(store, embedder, dataset, o, useText: false);
            var hybrid = await TimeQueriesAsync(store, embedder, dataset, o, useText: true);

            double recall = 0, precision = 0, mrr = 0;
            var tenantLeaks = 0;
            var retrieval = new ScopedRetrievalWorkflow(store, embedder);
            foreach (var query in dataset.Queries)
            {
                var outcome = await retrieval.RunAsync(query.Filter, query.Text, o.TopK, ct);
                tenantLeaks += outcome.Results.Count(r => r.Chunk.TenantId != query.Filter.TenantId || r.Chunk.ProjectId != query.Filter.ProjectId);
                var relevant = outcome.Results.Select(r => query.RelevantDocumentIds.Contains(r.Chunk.DocumentId)).ToArray();
                var distinctRelevant = outcome.Results.Where(r => query.RelevantDocumentIds.Contains(r.Chunk.DocumentId))
                    .Select(r => r.Chunk.DocumentId).Distinct().Count();
                recall += (double)distinctRelevant / Math.Min(o.TopK, query.RelevantDocumentIds.Count);
                precision += relevant.Length == 0 ? 0 : (double)relevant.Count(x => x) / relevant.Length;
                var first = Array.IndexOf(relevant, true);
                mrr += first < 0 ? 0 : 1.0 / (first + 1);
            }

            var count = dataset.Queries.Count;
            var privateLeaks = await CheckPrivateAsync(store, embedder, ingestion);
            var consistent = await CheckSupersedeAsync(store, embedder, ingestion);

            return new StoreReport(name, null, dataset.Documents.Count, chunks,
                dataset.Documents.Count / watch.Elapsed.TotalSeconds, chunks / watch.Elapsed.TotalSeconds,
                vectorOnly, hybrid, recall / count, precision / count, mrr / count, tenantLeaks, privateLeaks, consistent);
        }

        private static async Task<LatencyStats> TimeQueriesAsync(
            IKnowledgeStore store, DeterministicEmbedder embedder, GoldenDataset dataset, BenchmarkOptions o, bool useText)
        {
            var ct = CancellationToken.None;
            async Task Run(GoldenQuery q) =>
                await store.SearchHybridAsync(q.Filter, useText ? q.Text : string.Empty, embedder.Embed(q.Text), o.TopK, ct);

            for (var i = 0; i < o.Warmup; i++)
            {
                await Run(dataset.Queries[i % dataset.Queries.Count]);
            }

            var samples = new List<double>();
            for (var r = 0; r < o.Repetitions; r++)
            {
                foreach (var query in dataset.Queries)
                {
                    var start = Stopwatch.GetTimestamp();
                    await Run(query);
                    samples.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                }
            }

            samples.Sort();
            double P(double p) => samples[Math.Min(samples.Count - 1, (int)(p / 100 * samples.Count))];
            return new LatencyStats(P(50), P(95), P(99));
        }

        private static async Task<int> CheckPrivateAsync(IKnowledgeStore store, DeterministicEmbedder embedder, IncrementalIngestionWorkflow ingestion)
        {
            var ct = CancellationToken.None;
            await ingestion.IngestAsync(new IngestionRequest("tenant-0", "project-a", "owner", "private-doc", "policy", AccessScope.Private, "zebra secret roadmap"), ct);
            await Task.Delay(300, ct);
            var results = await store.SearchHybridAsync(new RetrievalFilter("tenant-0", "project-a", "stranger", ["policy"]), "zebra secret roadmap", embedder.Embed("zebra secret roadmap"), 10, ct);
            return results.Count(r => r.Chunk.DocumentId == "private-doc");
        }

        private static async Task<bool> CheckSupersedeAsync(IKnowledgeStore store, DeterministicEmbedder embedder, IncrementalIngestionWorkflow ingestion)
        {
            var ct = CancellationToken.None;
            var filter = new RetrievalFilter("tenant-0", "project-a", "user-1", ["policy"]);
            await ingestion.IngestAsync(new IngestionRequest("tenant-0", "project-a", "user-1", "versioned-doc", "policy", AccessScope.Project, "quokka original handbook"), ct);
            await ingestion.IngestAsync(new IngestionRequest("tenant-0", "project-a", "user-1", "versioned-doc", "policy", AccessScope.Project, "quokka revised handbook"), ct);
            await Task.Delay(300, ct);
            var results = await store.SearchHybridAsync(filter, "quokka handbook", embedder.Embed("quokka handbook"), 10, ct);
            var versioned = results.Where(r => r.Chunk.DocumentId == "versioned-doc").ToArray();
            return versioned.Length > 0 && versioned.All(r => r.Chunk.Version == 2);
        }
    }

    public static class MarkdownReport
    {
        public static string Render(BenchmarkReport report)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# Vector store benchmark (Tier 2, deterministic)").AppendLine();
            sb.AppendLine(report.Note).AppendLine();
            sb.AppendLine($"Parameters: tenants={report.Parameters.Tenants}, docs/topic={report.Parameters.DocumentsPerTopic}, warm-up={report.Parameters.Warmup}, repetitions={report.Parameters.Repetitions}, topK={report.Parameters.TopK}").AppendLine();
            sb.AppendLine("| store | docs/s | chunks/s | vector p50/p95/p99 ms | hybrid p50/p95/p99 ms | Recall@K (vs min(K, relevant)) | Precision@K | MRR | tenant leaks | private leaks | supersede ok |");
            sb.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|");
            foreach (var s in report.Stores)
            {
                if (s.Error is not null)
                {
                    sb.AppendLine($"| {s.Store} | FAILED: {s.Error.Replace('|', '/')} | | | | | | | | | |");
                    continue;
                }

                string L(LatencyStats? l) => l is null ? "-" : $"{l.P50Ms:F2}/{l.P95Ms:F2}/{l.P99Ms:F2}";
                sb.AppendLine($"| {s.Store} | {s.IngestDocsPerSecond:F1} | {s.IngestChunksPerSecond:F1} | {L(s.VectorOnly)} | {L(s.ScopedHybrid)} | {s.RecallAtK:F3} | {s.PrecisionAtK:F3} | {s.Mrr:F3} | {s.TenantLeaks} | {s.PrivateLeaks} | {s.SupersedeVisibilityConsistent} |");
            }

            if (report.Scenarios.Count > 0)
            {
                sb.AppendLine().AppendLine("## Agent Framework scenarios (MEM-213, deterministic, offline)").AppendLine();
                sb.AppendLine("| scenario | passed | ms | metrics |").AppendLine("|---|---|---|---|");
                foreach (var s in report.Scenarios)
                {
                    var metrics = s.Error is not null ? $"ERROR: {s.Error.Replace('|', '/')}" : string.Join(", ", s.Metrics.Select(m => $"{m.Key}={m.Value.Replace('|', '/')}"));
                    sb.AppendLine($"| {s.Scenario} | {s.Passed} | {s.DurationMs:F0} | {metrics} |");
                }
            }

            return sb.ToString();
        }
    }
}
