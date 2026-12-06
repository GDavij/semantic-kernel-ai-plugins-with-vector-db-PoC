using System.Globalization;
using System.Runtime.InteropServices;
using Core.Rag.Application;
using Core.Rag.Domain;
using StackExchange.Redis;

namespace Infra.Stores;

/// <summary>Redis Stack adapter using RediSearch FT.SEARCH with a pre-filtered KNN query.</summary>
public sealed class RedisKnowledgeStore(IConnectionMultiplexer redis, string index = "idx:knowledge") : IKnowledgeStore
{
    private const string Prefix = "chunk:";

    private IDatabase Db => redis.GetDatabase();

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Db.ExecuteAsync("FT.CREATE", index, "ON", "HASH", "PREFIX", "1", Prefix, "SCHEMA",
                "tenant_id", "TAG", "project_id", "TAG", "document_id", "TAG", "owner_user_id", "TAG", "document_type", "TAG",
                "status", "NUMERIC", "access_scope", "NUMERIC", "version", "NUMERIC", "text", "TEXT",
                "embedding", "VECTOR", "FLAT", "6", "TYPE", "FLOAT32", "DIM", "768", "DISTANCE_METRIC", "COSINE");
        }
        catch (RedisServerException e) when (e.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase))
        {
        }
    }

    public async Task UpsertChunksAsync(IReadOnlyList<DocumentChunk> chunks, CancellationToken cancellationToken)
    {
        foreach (var c in chunks)
        {
            await Db.HashSetAsync($"{Prefix}{c.TenantId}:{c.ChunkId}",
            [
                new("chunk_id", c.ChunkId), new("document_id", c.DocumentId), new("version", c.Version),
                new("chunk_index", c.ChunkIndex), new("tenant_id", c.TenantId), new("project_id", c.ProjectId),
                new("owner_user_id", c.OwnerUserId), new("document_type", c.DocumentType), new("status", (int)c.Status),
                new("access_scope", (int)c.AccessScope), new("text", c.Text), new("embedding", ToBytes(c.Embedding))
            ]);
        }
    }

    public async Task SupersedeDocumentAsync(string tenantId, string documentId, int upToVersion, CancellationToken cancellationToken)
    {
        var query = $"@tenant_id:{{{Esc(tenantId)}}} @document_id:{{{Esc(documentId)}}} @version:[-inf {upToVersion}]";
        foreach (var key in await KeysAsync(query))
        {
            await Db.HashSetAsync(key, "status", 1);
        }
    }

    public async Task<IReadOnlyList<RetrievalResult>> SearchHybridAsync(
        RetrievalFilter filter, string queryText, float[] queryEmbedding, int topK, CancellationToken cancellationToken)
    {
        var types = string.Join('|', filter.DocumentTypes.Select(Esc));
        var query = $"(@tenant_id:{{{Esc(filter.TenantId)}}} @project_id:{{{Esc(filter.ProjectId)}}} " +
                    $"@status:[{(int)filter.Status} {(int)filter.Status}] @document_type:{{{types}}} " +
                    $"@access_scope:[0 {(int)filter.MaxAccessScope}] (@access_scope:[0 1] | @owner_user_id:{{{Esc(filter.UserId)}}}))" +
                    $"=>[KNN {topK * 4} @embedding $vec AS dist]";
        var reply = await Db.ExecuteAsync("FT.SEARCH", index, query, "PARAMS", "2", "vec", ToBytes(queryEmbedding),
            "SORTBY", "dist", "LIMIT", "0", (topK * 4).ToString(CultureInfo.InvariantCulture), "DIALECT", "2");
        var items = (RedisResult[])reply!;
        var queryTokens = Tokenizer.Tokenize(queryText).ToHashSet();
        var results = new List<RetrievalResult>();

        for (var i = 1; i + 1 < items.Length; i += 2)
        {
            var fields = ToMap((RedisResult[])items[i + 1]!);
            var chunk = new DocumentChunk(
                fields["chunk_id"], fields["document_id"], int.Parse(fields["version"], CultureInfo.InvariantCulture),
                int.Parse(fields["chunk_index"], CultureInfo.InvariantCulture), fields["tenant_id"], fields["project_id"],
                fields["owner_user_id"], fields["document_type"], (DocumentStatus)int.Parse(fields["status"], CultureInfo.InvariantCulture),
                (AccessScope)int.Parse(fields["access_scope"], CultureInfo.InvariantCulture), fields["text"], []);
            var tokens = Tokenizer.Tokenize(chunk.Text).ToHashSet();
            var lexical = queryTokens.Count == 0 ? 0 : (double)queryTokens.Count(tokens.Contains) / queryTokens.Count;
            var cosine = 1 - double.Parse(fields["dist"], CultureInfo.InvariantCulture);
            results.Add(new RetrievalResult(chunk, (0.7 * cosine) + (0.3 * lexical)));
        }

        return results.OrderByDescending(r => r.Score).ThenBy(r => r.Chunk.ChunkId, StringComparer.Ordinal).Take(topK).ToArray();
    }

    public async Task DeleteByTenantAsync(string tenantId, CancellationToken cancellationToken)
    {
        foreach (var key in await KeysAsync($"@tenant_id:{{{Esc(tenantId)}}}"))
        {
            await Db.KeyDeleteAsync(key);
        }
    }

    private async Task<List<RedisKey>> KeysAsync(string query)
    {
        var reply = (RedisResult[])(await Db.ExecuteAsync("FT.SEARCH", index, query, "NOCONTENT", "LIMIT", "0", "10000"))!;
        return reply.Skip(1).Select(r => (RedisKey)(string)r!).ToList();
    }

    private static Dictionary<string, string> ToMap(RedisResult[] flat)
    {
        var map = new Dictionary<string, string>();
        for (var i = 0; i + 1 < flat.Length; i += 2)
        {
            map[(string)flat[i]!] = (string)flat[i + 1]!;
        }

        return map;
    }

    private static byte[] ToBytes(float[] vector) => MemoryMarshal.AsBytes(vector.AsSpan()).ToArray();

    private static string Esc(string value) =>
        string.Concat(value.Select(ch => char.IsLetterOrDigit(ch) || ch == '_' ? ch.ToString() : "\\" + ch));
}
