using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Core.Rag.Application;
using Core.Rag.Domain;

namespace Infra.Stores;

/// <summary>Qdrant adapter over the REST API; authorization is a payload filter evaluated with the vector query.</summary>
public sealed class QdrantKnowledgeStore(HttpClient http, string collection = "knowledge_chunks") : IKnowledgeStore
{
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        using var response = await http.PutAsJsonAsync(
            $"collections/{collection}",
            new { vectors = new { size = 768, distance = "Cosine" } },
            cancellationToken);
        if (response.StatusCode != System.Net.HttpStatusCode.Conflict)
        {
            response.EnsureSuccessStatusCode();
        }
    }

    public async Task UpsertChunksAsync(IReadOnlyList<DocumentChunk> chunks, CancellationToken cancellationToken)
    {
        var points = chunks.Select(c => new
        {
            id = StableId.From(c.TenantId, c.ChunkId),
            vector = c.Embedding,
            payload = new
            {
                chunk_id = c.ChunkId, document_id = c.DocumentId, version = c.Version, chunk_index = c.ChunkIndex,
                tenant_id = c.TenantId, project_id = c.ProjectId, owner_user_id = c.OwnerUserId,
                document_type = c.DocumentType, status = (int)c.Status, access_scope = (int)c.AccessScope, text = c.Text
            }
        });
        using var response = await http.PutAsJsonAsync($"collections/{collection}/points?wait=true", new { points }, cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    public async Task SupersedeDocumentAsync(string tenantId, string documentId, int upToVersion, CancellationToken cancellationToken)
    {
        var body = new
        {
            payload = new { status = 1 },
            filter = new
            {
                must = new object[]
                {
                    new { key = "tenant_id", match = new { value = tenantId } },
                    new { key = "document_id", match = new { value = documentId } },
                    new { key = "version", range = new { lte = upToVersion } }
                }
            }
        };
        using var response = await http.PostAsJsonAsync($"collections/{collection}/points/payload?wait=true", body, cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    public async Task<IReadOnlyList<RetrievalResult>> SearchHybridAsync(
        RetrievalFilter filter, string queryText, float[] queryEmbedding, int topK, CancellationToken cancellationToken)
    {
        var body = new
        {
            vector = queryEmbedding,
            limit = Math.Max(topK * 4, topK),
            with_payload = true,
            with_vector = true,
            filter = new
            {
                must = new object[]
                {
                    new { key = "tenant_id", match = new { value = filter.TenantId } },
                    new { key = "project_id", match = new { value = filter.ProjectId } },
                    new { key = "status", match = new { value = (int)filter.Status } },
                    new { key = "document_type", match = new { any = filter.DocumentTypes } },
                    new { key = "access_scope", range = new { lte = (int)filter.MaxAccessScope } }
                },
                should = new object[]
                {
                    new { key = "access_scope", range = new { lt = (int)AccessScope.Private } },
                    new { key = "owner_user_id", match = new { value = filter.UserId } }
                }
            }
        };
        using var response = await http.PostAsJsonAsync($"collections/{collection}/points/search", body, cancellationToken);
        response.EnsureSuccessStatusCode();
        var root = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken))!;
        var queryTokens = Tokenizer.Tokenize(queryText).ToHashSet();

        return root["result"]!.AsArray()
            .Select(point =>
            {
                var p = point!["payload"]!;
                var chunk = new DocumentChunk(
                    p["chunk_id"]!.GetValue<string>(), p["document_id"]!.GetValue<string>(), p["version"]!.GetValue<int>(),
                    p["chunk_index"]!.GetValue<int>(), p["tenant_id"]!.GetValue<string>(), p["project_id"]!.GetValue<string>(),
                    p["owner_user_id"]!.GetValue<string>(), p["document_type"]!.GetValue<string>(),
                    (DocumentStatus)p["status"]!.GetValue<int>(), (AccessScope)p["access_scope"]!.GetValue<int>(),
                    p["text"]!.GetValue<string>(), []);
                var chunkTokens = Tokenizer.Tokenize(chunk.Text).ToHashSet();
                var lexical = queryTokens.Count == 0 ? 0 : (double)queryTokens.Count(chunkTokens.Contains) / queryTokens.Count;
                return new RetrievalResult(chunk, (0.7 * point["score"]!.GetValue<double>()) + (0.3 * lexical));
            })
            .OrderByDescending(r => r.Score)
            .ThenBy(r => r.Chunk.ChunkId, StringComparer.Ordinal)
            .Take(topK)
            .ToArray();
    }

    public async Task DeleteByTenantAsync(string tenantId, CancellationToken cancellationToken)
    {
        var body = new { filter = new { must = new object[] { new { key = "tenant_id", match = new { value = tenantId } } } } };
        using var response = await http.PostAsJsonAsync($"collections/{collection}/points/delete?wait=true", body, cancellationToken);
        response.EnsureSuccessStatusCode();
    }
}

internal static class StableId
{
    public static string From(string tenantId, string chunkId)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{tenantId}/{chunkId}"));
        return new Guid(hash.AsSpan(0, 16)).ToString();
    }
}
