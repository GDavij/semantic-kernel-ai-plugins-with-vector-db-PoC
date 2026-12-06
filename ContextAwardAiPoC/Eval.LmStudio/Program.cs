using System.Net.Http.Json;
using System.Text.Json;
using Core.Rag.Application;
using Core.Rag.Domain;
using Core.Rag.Workflows;

// Tier 3 (optional, local): semantic retrieval quality with real embeddings from an OpenAI-compatible server.
// It is reported separately and never combined with the deterministic Tier 1/Tier 2 results.
var endpoint = Environment.GetEnvironmentVariable("LMSTUDIO_ENDPOINT") ?? "http://localhost:1234/v1/";
var model = Environment.GetEnvironmentVariable("LMSTUDIO_EMBEDDING_MODEL") ?? "text-embedding-nomic-embed-text-v1.5";
var output = Environment.GetEnvironmentVariable("EVAL_OUTPUT") ?? "eval-results";
const int topK = 4;

using var http = new HttpClient { BaseAddress = new Uri(endpoint), Timeout = TimeSpan.FromSeconds(60) };
try
{
    using var probe = await http.GetAsync("models");
    probe.EnsureSuccessStatusCode();
}
catch (Exception e)
{
    Console.Error.WriteLine($"Embedding server not reachable at {endpoint}: {e.Message}. Tier 3 is optional; skipping.");
    return 2;
}

// Documents describe a topic in topic-specific words; queries paraphrase it WITHOUT reusing those words.
var topics = new (string Id, string Text, string Paraphrase)[]
{
    ("refund", "Customers may request their money back within thirty days; refunds are issued to the original payment method.", "How do buyers get reimbursed after returning something?"),
    ("shipping", "Parcels leave the warehouse within two business days and carriers provide a tracking number.", "When will my package be dispatched and how can I follow it?"),
    ("security", "Accounts require multi-factor sign-in and passwords are rotated every ninety days.", "What protections exist to stop someone from breaking into a profile?"),
    ("onboarding", "New employees receive a laptop, accounts and a mentor during their first week.", "What happens when a new hire joins the company?"),
    ("inventory", "Stock levels are counted weekly and low items trigger a replenishment order.", "How does the company make sure shelves do not run empty?"),
    ("billing", "Invoices are generated monthly and payment is due within fifteen days of issue.", "When do I have to pay the monthly statement?"),
};

async Task<IReadOnlyList<(string Id, double Recall, double Mrr)>> EvaluateAsync(string name, Func<string, Task<float[]>> embed)
{
    var store = new InMemoryKnowledgeStore();
    foreach (var (id, text, _) in topics)
    {
        var chunk = new DocumentChunk($"{id}:c0", id, 1, 0, "t", "p", "u", "doc", DocumentStatus.Active, AccessScope.Project, text, await embed(text));
        await store.UpsertChunksAsync([chunk], CancellationToken.None);
    }

    var filter = new RetrievalFilter("t", "p", "u", ["doc"]);
    var rows = new List<(string, double, double)>();
    foreach (var (id, _, paraphrase) in topics)
    {
        // Vector-only: empty query text disables the lexical component so only embedding quality is measured.
        var results = await store.SearchHybridAsync(filter, string.Empty, await embed(paraphrase), topK, CancellationToken.None);
        var rank = results.Select((r, i) => (r, i)).FirstOrDefault(x => x.r.Chunk.DocumentId == id, default).i;
        var found = results.Any(r => r.Chunk.DocumentId == id);
        rows.Add((id, found ? 1 : 0, found ? 1.0 / (rank + 1) : 0));
    }

    Console.WriteLine($"{name}: Recall@{topK}={rows.Average(r => r.Item2):F3} MRR={rows.Average(r => r.Item3):F3}");
    return rows;
}

var hashing = new DeterministicEmbedder();
var baseline = await EvaluateAsync("deterministic-hashing", text => Task.FromResult(hashing.Embed(text)));

async Task<float[]> RemoteEmbedAsync(string text)
{
    using var response = await http.PostAsJsonAsync("embeddings", new { model, input = text });
    response.EnsureSuccessStatusCode();
    using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    return doc.RootElement.GetProperty("data")[0].GetProperty("embedding").EnumerateArray().Select(e => e.GetSingle()).ToArray();
}

var semantic = await EvaluateAsync($"remote-embedding ({model})", RemoteEmbedAsync);

Directory.CreateDirectory(output);
var report = new
{
    Tier = "tier3-local-embedding-eval",
    Note = "Six paraphrase queries over six single-chunk documents. Small and illustrative; not comparable with Tier 1/2 and not a general quality claim.",
    Model = model,
    TopK = topK,
    Baseline = new { Recall = baseline.Average(r => r.Recall), Mrr = baseline.Average(r => r.Mrr) },
    Remote = new { Recall = semantic.Average(r => r.Recall), Mrr = semantic.Average(r => r.Mrr) },
};
await File.WriteAllTextAsync(Path.Combine(output, "tier3.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
return 0;
