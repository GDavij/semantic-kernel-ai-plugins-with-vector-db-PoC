using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Core.Rag.Application;
using Core.Rag.Domain;

namespace Infra.Stores;

/// <summary>Weaviate adapter over REST/GraphQL; vectors are supplied by the caller (no server-side vectorizer).</summary>
public sealed class WeaviateKnowledgeStore(HttpClient http, string className = "KnowledgeChunk") : IKnowledgeStore
{
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        var properties = new object[]
        {
            Prop("chunkId", "text"), Prop("documentId", "text"), Prop("version", "int"), Prop("chunkIndex", "int"),
            Prop("tenantId", "text"), Prop("projectId", "text"), Prop("ownerUserId", "text"), Prop("documentType", "text"),
            Prop("status", "int"), Prop("accessScope", "int"), Prop("body", "text")
        };
        using var response = await http.PostAsJsonAsync(
            "v1/schema", new { @class = className, vectorizer = "none", properties }, cancellationToken);
        if (!response.IsSuccessStatusCode && (int)response.StatusCode != 422)
        {
            response.EnsureSuccessStatusCode();
        }
    }

    public async Task UpsertChunksAsync(IReadOnlyList<DocumentChunk> chunks, CancellationToken cancellationToken)
    {
        var objects = chunks.Select(c => new
        {
            @class = className,
            id = StableId.From(c.TenantId, c.ChunkId),
            vector = c.Embedding,
            properties = new
            {
                chunkId = c.ChunkId, documentId = c.DocumentId, version = c.Version, chunkIndex = c.ChunkIndex,
                tenantId = c.TenantId, projectId = c.ProjectId, ownerUserId = c.OwnerUserId, documentType = c.DocumentType,
                status = (int)c.Status, accessScope = (int)c.AccessScope, body = c.Text
            }
        });
        using var response = await http.PostAsJsonAsync("v1/batch/objects", new { objects }, cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    public async Task SupersedeDocumentAsync(string tenantId, string documentId, int upToVersion, CancellationToken cancellationToken)
    {
        var where = And(Eq("tenantId", tenantId), Eq("documentId", documentId), new JsonObject
        {
            ["path"] = new JsonArray("version"), ["operator"] = "LessThanEqual", ["valueInt"] = upToVersion
        });
        var ids = await QueryAsync($$"""{ Get { {{className}}(where: {{ToGraphQl(where)}}, limit: 10000) { _additional { id } } } }""", cancellationToken);
        foreach (var node in ids)
        {
            var id = node!["_additional"]!["id"]!.GetValue<string>();
            using var patch = await http.PatchAsJsonAsync($"v1/objects/{className}/{id}", new { properties = new { status = 1 } }, cancellationToken);
            patch.EnsureSuccessStatusCode();
        }
    }

    public async Task<IReadOnlyList<RetrievalResult>> SearchHybridAsync(
        RetrievalFilter filter, string queryText, float[] queryEmbedding, int topK, CancellationToken cancellationToken)
    {
        var types = new JsonObject
        {
            ["operator"] = "Or",
            ["operands"] = new JsonArray(filter.DocumentTypes.Select(t => (JsonNode)Eq("documentType", t)).ToArray())
        };
        var scope = new JsonObject
        {
            ["operator"] = "Or",
            ["operands"] = new JsonArray(
                new JsonObject { ["path"] = new JsonArray("accessScope"), ["operator"] = "LessThan", ["valueInt"] = (int)AccessScope.Private },
                Eq("ownerUserId", filter.UserId))
        };
        var where = And(
            Eq("tenantId", filter.TenantId), Eq("projectId", filter.ProjectId),
            new JsonObject { ["path"] = new JsonArray("status"), ["operator"] = "Equal", ["valueInt"] = (int)filter.Status },
            new JsonObject { ["path"] = new JsonArray("accessScope"), ["operator"] = "LessThanEqual", ["valueInt"] = (int)filter.MaxAccessScope },
            types, scope);

        var vector = string.Join(',', queryEmbedding.Select(v => v.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var query = $$"""
            { Get { {{className}}(nearVector: {vector: [{{vector}}]}, where: {{ToGraphQl(where)}}, limit: {{topK * 4}})
              { chunkId documentId version chunkIndex tenantId projectId ownerUserId documentType status accessScope body _additional { certainty } } } }
            """;
        var rows = await QueryAsync(query, cancellationToken);
        var queryTokens = Tokenizer.Tokenize(queryText).ToHashSet();

        return rows
            .Select(row =>
            {
                var chunk = new DocumentChunk(
                    row!["chunkId"]!.GetValue<string>(), row["documentId"]!.GetValue<string>(), row["version"]!.GetValue<int>(),
                    row["chunkIndex"]!.GetValue<int>(), row["tenantId"]!.GetValue<string>(), row["projectId"]!.GetValue<string>(),
                    row["ownerUserId"]!.GetValue<string>(), row["documentType"]!.GetValue<string>(),
                    (DocumentStatus)row["status"]!.GetValue<int>(), (AccessScope)row["accessScope"]!.GetValue<int>(),
                    row["body"]!.GetValue<string>(), []);
                var tokens = Tokenizer.Tokenize(chunk.Text).ToHashSet();
                var lexical = queryTokens.Count == 0 ? 0 : (double)queryTokens.Count(tokens.Contains) / queryTokens.Count;
                var cosine = (2 * row["_additional"]!["certainty"]!.GetValue<double>()) - 1;
                return new RetrievalResult(chunk, (0.7 * cosine) + (0.3 * lexical));
            })
            .OrderByDescending(r => r.Score)
            .ThenBy(r => r.Chunk.ChunkId, StringComparer.Ordinal)
            .Take(topK)
            .ToArray();
    }

    public async Task DeleteByTenantAsync(string tenantId, CancellationToken cancellationToken)
    {
        var body = new { match = new { @class = className, where = new { path = new[] { "tenantId" }, @operator = "Equal", valueText = tenantId } } };
        using var request = new HttpRequestMessage(HttpMethod.Delete, "v1/batch/objects") { Content = JsonContent.Create(body) };
        using var response = await http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    private async Task<JsonArray> QueryAsync(string graphQl, CancellationToken cancellationToken)
    {
        using var response = await http.PostAsJsonAsync("v1/graphql", new { query = graphQl }, cancellationToken);
        response.EnsureSuccessStatusCode();
        var root = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken))!;
        if (root["errors"] is not null)
        {
            var message = root["errors"]![0]!["message"]!.GetValue<string>();
            throw new InvalidOperationException($"Weaviate query failed: {message[..Math.Min(200, message.Length)]}");
        }

        return root["data"]!["Get"]![className]!.AsArray();
    }

    private static string ToGraphQl(JsonNode? node, string? key = null) => node switch
    {
        JsonObject o => "{" + string.Join(',', o.Select(p => $"{p.Key}:{ToGraphQl(p.Value, p.Key)}")) + "}",
        JsonArray a => "[" + string.Join(',', a.Select(i => ToGraphQl(i))) + "]",
        JsonValue v when key == "operator" => v.GetValue<string>(),
        JsonValue v when v.TryGetValue<string>(out var text) => System.Text.Json.JsonSerializer.Serialize(text),
        _ => node!.ToJsonString()
    };

    private static JsonObject Eq(string path, string value) =>
        new() { ["path"] = new JsonArray(path), ["operator"] = "Equal", ["valueText"] = value };

    private static JsonObject And(params JsonNode[] operands) =>
        new() { ["operator"] = "And", ["operands"] = new JsonArray(operands.Select(o => o.DeepClone()).ToArray()) };

    private static object Prop(string name, string type) => new { name, dataType = new[] { type } };
}
