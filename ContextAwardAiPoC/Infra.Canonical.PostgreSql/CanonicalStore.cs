using Core.Rag.Domain;
using Npgsql;

namespace Infra.Canonical.PostgreSql;

public sealed record CanonicalDocument(
    string DocumentId,
    int Version,
    string ProjectId,
    string OwnerUserId,
    string DocumentType,
    DocumentStatus Status,
    AccessScope AccessScope,
    string Body);

/// <summary>
/// Tenant-scoped access to canonical state. Every operation runs in a transaction that sets
/// <c>app.tenant_id</c> locally, so PostgreSQL row-level security enforces isolation even if a query forgets a filter.
/// The connecting role must not be a superuser and must not own the tables without FORCE RLS.
/// </summary>
public sealed class CanonicalStore(NpgsqlDataSource dataSource)
{
    public async Task SaveDocumentAsync(string tenantId, CanonicalDocument document, CancellationToken cancellationToken)
    {
        await using var scope = await TenantScope.OpenAsync(dataSource, tenantId, cancellationToken);
        await using (var supersede = scope.Command(
            "UPDATE canonical_documents SET status = 1 WHERE document_id = @d AND version < @v AND status = 0"))
        {
            supersede.Parameters.AddWithValue("d", document.DocumentId);
            supersede.Parameters.AddWithValue("v", document.Version);
            await supersede.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var insert = scope.Command(
            """
            INSERT INTO canonical_documents (tenant_id, document_id, version, project_id, owner_user_id, document_type, status, access_scope, body)
            VALUES (@t, @d, @v, @p, @o, @dt, @s, @a, @b)
            """);
        insert.Parameters.AddWithValue("t", tenantId);
        insert.Parameters.AddWithValue("d", document.DocumentId);
        insert.Parameters.AddWithValue("v", document.Version);
        insert.Parameters.AddWithValue("p", document.ProjectId);
        insert.Parameters.AddWithValue("o", document.OwnerUserId);
        insert.Parameters.AddWithValue("dt", document.DocumentType);
        insert.Parameters.AddWithValue("s", (int)document.Status);
        insert.Parameters.AddWithValue("a", (int)document.AccessScope);
        insert.Parameters.AddWithValue("b", document.Body);
        await insert.ExecuteNonQueryAsync(cancellationToken);
        await scope.CommitAsync(cancellationToken);
    }

    /// <summary>Authoritative visibility check; mirrors the filter every derived store must apply.</summary>
    public async Task<IReadOnlyList<CanonicalDocument>> ListVisibleAsync(string tenantId, RetrievalFilter filter, CancellationToken cancellationToken)
    {
        await using var scope = await TenantScope.OpenAsync(dataSource, tenantId, cancellationToken);
        await using var command = scope.Command(
            """
            SELECT document_id, version, project_id, owner_user_id, document_type, status, access_scope, body
            FROM canonical_documents
            WHERE project_id = @p AND status = @s AND document_type = ANY(@types)
              AND access_scope <= @max AND (access_scope <> 2 OR owner_user_id = @u)
            ORDER BY document_id, version
            """);
        command.Parameters.AddWithValue("p", filter.ProjectId);
        command.Parameters.AddWithValue("s", (int)filter.Status);
        command.Parameters.AddWithValue("types", filter.DocumentTypes.ToArray());
        command.Parameters.AddWithValue("max", (int)filter.MaxAccessScope);
        command.Parameters.AddWithValue("u", filter.UserId);

        var documents = new List<CanonicalDocument>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            documents.Add(new CanonicalDocument(
                reader.GetString(0), reader.GetInt32(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                (DocumentStatus)reader.GetInt32(5), (AccessScope)reader.GetInt32(6), reader.GetString(7)));
        }

        return documents;
    }

    public async Task AppendReceiptAsync(string tenantId, AuditReceipt receipt, CancellationToken cancellationToken)
    {
        await using var scope = await TenantScope.OpenAsync(dataSource, tenantId, cancellationToken);
        await using var command = scope.Command(
            """
            INSERT INTO audit_receipts VALUES (@t, @id, @pid, @hash, @pp, @ar, @dec, @actor, @at)
            """);
        command.Parameters.AddWithValue("t", tenantId);
        command.Parameters.AddWithValue("id", receipt.ReceiptId);
        command.Parameters.AddWithValue("pid", receipt.ProposalId);
        command.Parameters.AddWithValue("hash", receipt.ProposalHash);
        command.Parameters.AddWithValue("pp", receipt.PolicyPassed);
        command.Parameters.AddWithValue("ar", receipt.ApprovalRequired);
        command.Parameters.AddWithValue("dec", receipt.Decision);
        command.Parameters.AddWithValue("actor", receipt.Actor);
        command.Parameters.AddWithValue("at", receipt.RecordedAt);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await scope.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AuditReceipt>> ListReceiptsAsync(string tenantId, CancellationToken cancellationToken)
    {
        await using var scope = await TenantScope.OpenAsync(dataSource, tenantId, cancellationToken);
        await using var command = scope.Command(
            "SELECT receipt_id, proposal_id, proposal_hash, policy_passed, approval_required, decision, actor, recorded_at FROM audit_receipts ORDER BY recorded_at, receipt_id");
        var receipts = new List<AuditReceipt>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            receipts.Add(new AuditReceipt(
                reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetBoolean(3), reader.GetBoolean(4),
                reader.GetString(5), reader.GetString(6), reader.GetFieldValue<DateTimeOffset>(7)));
        }

        return receipts;
    }

    public async Task AppendAmbiguityEventAsync(string tenantId, AmbiguityResolutionEvent resolutionEvent, CancellationToken cancellationToken)
    {
        await using var scope = await TenantScope.OpenAsync(dataSource, tenantId, cancellationToken);
        await using var command = scope.Command("INSERT INTO ambiguity_events VALUES (@t, @id, @s, @r, @by, @c, @at)");
        command.Parameters.AddWithValue("t", tenantId);
        command.Parameters.AddWithValue("id", resolutionEvent.EventId);
        command.Parameters.AddWithValue("s", resolutionEvent.SubjectId);
        command.Parameters.AddWithValue("r", resolutionEvent.Resolution);
        command.Parameters.AddWithValue("by", resolutionEvent.ResolvedBy);
        command.Parameters.AddWithValue("c", (object?)resolutionEvent.CorrectsEventId ?? DBNull.Value);
        command.Parameters.AddWithValue("at", resolutionEvent.RecordedAt);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await scope.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AmbiguityResolutionEvent>> ListAmbiguityEventsAsync(string tenantId, CancellationToken cancellationToken)
    {
        await using var scope = await TenantScope.OpenAsync(dataSource, tenantId, cancellationToken);
        await using var command = scope.Command(
            "SELECT event_id, subject_id, resolution, resolved_by, corrects_event_id, recorded_at FROM ambiguity_events ORDER BY recorded_at, event_id");
        var events = new List<AmbiguityResolutionEvent>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            events.Add(new AmbiguityResolutionEvent(
                reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetFieldValue<DateTimeOffset>(5)));
        }

        return events;
    }

    private sealed class TenantScope : IAsyncDisposable
    {
        private readonly NpgsqlConnection _connection;
        private readonly NpgsqlTransaction _transaction;

        private TenantScope(NpgsqlConnection connection, NpgsqlTransaction transaction)
        {
            _connection = connection;
            _transaction = transaction;
        }

        public static async Task<TenantScope> OpenAsync(NpgsqlDataSource dataSource, string tenantId, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
            var connection = await dataSource.OpenConnectionAsync(cancellationToken);
            var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using var set = new NpgsqlCommand("SELECT set_config('app.tenant_id', @t, true)", connection, transaction);
            set.Parameters.AddWithValue("t", tenantId);
            await set.ExecuteNonQueryAsync(cancellationToken);
            return new TenantScope(connection, transaction);
        }

        public NpgsqlCommand Command(string sql) => new(sql, _connection, _transaction);

        public Task CommitAsync(CancellationToken cancellationToken) => _transaction.CommitAsync(cancellationToken);

        public async ValueTask DisposeAsync()
        {
            await _transaction.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
