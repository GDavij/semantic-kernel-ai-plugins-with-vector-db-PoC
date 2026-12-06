using Core.Rag.Domain;
using Npgsql;
using Pgvector;

namespace Infra.Stores;

/// <summary>pgvector adapter. Filters are applied in SQL (WHERE) before ordering by distance.</summary>
public sealed class PgVectorKnowledgeStore(NpgsqlDataSource dataSource) : IKnowledgeStore
{
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            CREATE EXTENSION IF NOT EXISTS vector;
            CREATE TABLE IF NOT EXISTS knowledge_chunks (
                tenant_id text NOT NULL, chunk_id text NOT NULL, document_id text NOT NULL,
                version int NOT NULL, chunk_index int NOT NULL, project_id text NOT NULL,
                owner_user_id text NOT NULL, document_type text NOT NULL, status int NOT NULL,
                access_scope int NOT NULL, body text NOT NULL, embedding vector(768) NOT NULL,
                PRIMARY KEY (tenant_id, chunk_id));
            CREATE INDEX IF NOT EXISTS ix_knowledge_scope ON knowledge_chunks (tenant_id, project_id, status);
            """,
            connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await connection.ReloadTypesAsync(cancellationToken);
    }

    public async Task UpsertChunksAsync(IReadOnlyList<DocumentChunk> chunks, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        foreach (var chunk in chunks)
        {
            await using var command = new NpgsqlCommand(
                """
                INSERT INTO knowledge_chunks VALUES (@t,@c,@d,@v,@i,@p,@o,@dt,@s,@a,@b,@e)
                ON CONFLICT (tenant_id, chunk_id) DO UPDATE SET status = EXCLUDED.status, body = EXCLUDED.body, embedding = EXCLUDED.embedding
                """,
                connection);
            command.Parameters.AddWithValue("t", chunk.TenantId);
            command.Parameters.AddWithValue("c", chunk.ChunkId);
            command.Parameters.AddWithValue("d", chunk.DocumentId);
            command.Parameters.AddWithValue("v", chunk.Version);
            command.Parameters.AddWithValue("i", chunk.ChunkIndex);
            command.Parameters.AddWithValue("p", chunk.ProjectId);
            command.Parameters.AddWithValue("o", chunk.OwnerUserId);
            command.Parameters.AddWithValue("dt", chunk.DocumentType);
            command.Parameters.AddWithValue("s", (int)chunk.Status);
            command.Parameters.AddWithValue("a", (int)chunk.AccessScope);
            command.Parameters.AddWithValue("b", chunk.Text);
            command.Parameters.AddWithValue("e", new Vector(chunk.Embedding));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    public async Task SupersedeDocumentAsync(string tenantId, string documentId, int upToVersion, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            "UPDATE knowledge_chunks SET status = 1 WHERE tenant_id=@t AND document_id=@d AND version <= @v");
        command.Parameters.AddWithValue("t", tenantId);
        command.Parameters.AddWithValue("d", documentId);
        command.Parameters.AddWithValue("v", upToVersion);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<RetrievalResult>> SearchHybridAsync(
        RetrievalFilter filter, string queryText, float[] queryEmbedding, int topK, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT chunk_id, document_id, version, chunk_index, tenant_id, project_id, owner_user_id,
                   document_type, status, access_scope, body, embedding,
                   0.7 * (1 - (embedding <=> @q)) + 0.3 * ts_rank(to_tsvector('simple', body), plainto_tsquery('simple', @text)) AS score
            FROM knowledge_chunks
            WHERE tenant_id=@t AND project_id=@p AND status=@s AND document_type = ANY(@types)
              AND access_scope <= @maxScope AND (access_scope <> 2 OR owner_user_id=@u)
            ORDER BY score DESC, chunk_id LIMIT @k
            """);
        command.Parameters.AddWithValue("q", new Vector(queryEmbedding));
        command.Parameters.AddWithValue("text", queryText);
        command.Parameters.AddWithValue("t", filter.TenantId);
        command.Parameters.AddWithValue("p", filter.ProjectId);
        command.Parameters.AddWithValue("s", (int)filter.Status);
        command.Parameters.AddWithValue("types", filter.DocumentTypes.ToArray());
        command.Parameters.AddWithValue("maxScope", (int)filter.MaxAccessScope);
        command.Parameters.AddWithValue("u", filter.UserId);
        command.Parameters.AddWithValue("k", topK);

        var results = new List<RetrievalResult>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var chunk = new DocumentChunk(
                reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetString(4),
                reader.GetString(5), reader.GetString(6), reader.GetString(7), (DocumentStatus)reader.GetInt32(8),
                (AccessScope)reader.GetInt32(9), reader.GetString(10), reader.GetFieldValue<Vector>(11).ToArray());
            results.Add(new RetrievalResult(chunk, Convert.ToDouble(reader.GetValue(12))));
        }

        return results;
    }

    public async Task DeleteByTenantAsync(string tenantId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("DELETE FROM knowledge_chunks WHERE tenant_id=@t");
        command.Parameters.AddWithValue("t", tenantId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
