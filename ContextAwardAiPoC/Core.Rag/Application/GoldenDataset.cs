using Core.Rag.Domain;
using Core.Rag.Workflows;

namespace Core.Rag.Application;

public sealed record GoldenQuery(RetrievalFilter Filter, string Text, IReadOnlySet<string> RelevantDocumentIds);

public sealed record GoldenDataset(IReadOnlyList<IngestionRequest> Documents, IReadOnlyList<GoldenQuery> Queries);

/// <summary>Deterministic synthetic dataset: tenants, projects and topics generated from fixed vocabularies.</summary>
public static class GoldenDatasetFactory
{
    private static readonly string[] Topics =
        ["invoice", "shipping", "warranty", "onboarding", "security", "billing", "refund", "inventory"];

    public static GoldenDataset Create(int tenants = 3, int documentsPerTopic = 4)
    {
        var documents = new List<IngestionRequest>();
        var queries = new List<GoldenQuery>();

        for (var t = 0; t < tenants; t++)
        {
            var tenant = $"tenant-{t}";
            foreach (var topic in Topics)
            {
                var relevant = new HashSet<string>(StringComparer.Ordinal);
                for (var d = 0; d < documentsPerTopic; d++)
                {
                    var id = $"{tenant}-{topic}-{d}";
                    relevant.Add(id);
                    documents.Add(new IngestionRequest(
                        tenant, "project-a", "user-1", id, "policy", AccessScope.Project,
                        $"{topic} policy {topic} procedure number {d} for {tenant}. Handling {topic} requests requires review of {topic} records."));
                }

                var filter = new RetrievalFilter(tenant, "project-a", "user-1", ["policy"]);
                queries.Add(new GoldenQuery(filter, $"{topic} procedure policy", relevant));
            }
        }

        return new GoldenDataset(documents, queries);
    }
}
