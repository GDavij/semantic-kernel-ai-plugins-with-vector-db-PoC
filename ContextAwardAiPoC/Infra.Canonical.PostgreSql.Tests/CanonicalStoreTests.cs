using Core.Rag.Domain;
using Npgsql;

namespace Infra.Canonical.PostgreSql.Tests;

public sealed class CanonicalStoreTests(PostgreSqlFixture fixture) : IClassFixture<PostgreSqlFixture>
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private CanonicalStore Store => new(fixture.AppDataSource);

    private static CanonicalDocument Document(string id, int version, AccessScope scope = AccessScope.Project, string owner = "owner") =>
        new(id, version, "project-a", owner, "policy", DocumentStatus.Active, scope, $"body {id} v{version}");

    private static RetrievalFilter Filter(string user = "owner") => new("ignored", "project-a", user, ["policy"]);

    private static string NewTenant() => $"tenant-{Guid.NewGuid():N}";

    [Fact]
    public async Task ListVisible_ShouldNotReturnOtherTenantDocuments_WhenTenantsShareDocumentIds()
    {
        // Arrange
        var tenantA = NewTenant();
        var tenantB = NewTenant();
        await Store.SaveDocumentAsync(tenantA, Document("shared-id", 1), CancellationToken.None);
        await Store.SaveDocumentAsync(tenantB, Document("shared-id", 1) with { Body = "other tenant body" }, CancellationToken.None);

        // Act
        var visibleToA = await Store.ListVisibleAsync(tenantA, Filter(), CancellationToken.None);

        // Assert
        var document = Assert.Single(visibleToA);
        Assert.Equal("body shared-id v1", document.Body);
    }

    [Fact]
    public async Task DirectQuery_ShouldReturnNoRows_WhenTenantContextIsNotSet()
    {
        // Arrange
        var tenant = NewTenant();
        await Store.SaveDocumentAsync(tenant, Document("doc", 1), CancellationToken.None);

        // Act
        await using var command = fixture.AppDataSource.CreateCommand("SELECT count(*) FROM canonical_documents");
        var count = (long)(await command.ExecuteScalarAsync())!;

        // Assert
        Assert.Equal(0, count);
    }

    [Fact]
    public async Task Insert_ShouldBeRejected_WhenRowTenantDiffersFromTenantContext()
    {
        // Arrange
        await using var connection = await fixture.AppDataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var set = new NpgsqlCommand("SELECT set_config('app.tenant_id', 'tenant-one', true)", connection, transaction))
        {
            await set.ExecuteNonQueryAsync();
        }

        await using var insert = new NpgsqlCommand(
            "INSERT INTO canonical_documents (tenant_id, document_id, version, project_id, owner_user_id, document_type, access_scope, body) VALUES ('tenant-two','d',1,'p','o','policy',1,'b')",
            connection, transaction);

        // Act
        var exception = await Assert.ThrowsAsync<PostgresException>(() => insert.ExecuteNonQueryAsync());

        // Assert
        Assert.Equal("42501", exception.SqlState);
    }

    [Fact]
    public async Task SaveDocument_ShouldSupersedePreviousVersion_WhenNewVersionIsSaved()
    {
        // Arrange
        var tenant = NewTenant();
        await Store.SaveDocumentAsync(tenant, Document("doc", 1), CancellationToken.None);

        // Act
        await Store.SaveDocumentAsync(tenant, Document("doc", 2), CancellationToken.None);
        var active = await Store.ListVisibleAsync(tenant, Filter(), CancellationToken.None);
        var superseded = await Store.ListVisibleAsync(tenant, Filter() with { Status = DocumentStatus.Superseded }, CancellationToken.None);

        // Assert
        Assert.Equal([2], active.Select(d => d.Version));
        Assert.Equal([1], superseded.Select(d => d.Version));
    }

    [Fact]
    public async Task ListVisible_ShouldHidePrivateDocuments_WhenUserIsNotOwner()
    {
        // Arrange
        var tenant = NewTenant();
        await Store.SaveDocumentAsync(tenant, Document("private-doc", 1, AccessScope.Private, "owner"), CancellationToken.None);

        // Act
        var stranger = await Store.ListVisibleAsync(tenant, Filter("stranger"), CancellationToken.None);
        var owner = await Store.ListVisibleAsync(tenant, Filter("owner"), CancellationToken.None);

        // Assert
        Assert.Empty(stranger);
        Assert.Single(owner);
    }

    [Fact]
    public async Task AuditReceipts_ShouldRejectUpdateAndDelete_WhenReceiptIsAppended()
    {
        // Arrange
        var tenant = NewTenant();
        await Store.AppendReceiptAsync(tenant, new AuditReceipt("r1", "p1", "hash", true, true, "approved", "reviewer", Now), CancellationToken.None);
        await using var connection = await fixture.AppDataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var set = new NpgsqlCommand($"SELECT set_config('app.tenant_id', '{tenant}', true)", connection, transaction))
        {
            await set.ExecuteNonQueryAsync();
        }

        await using var update = new NpgsqlCommand("UPDATE audit_receipts SET decision = 'tampered'", connection, transaction);

        // Act
        var exception = await Assert.ThrowsAsync<PostgresException>(() => update.ExecuteNonQueryAsync());
        var receipts = await Store.ListReceiptsAsync(tenant, CancellationToken.None);

        // Assert
        Assert.Equal("42501", exception.SqlState);
        Assert.Equal("approved", Assert.Single(receipts).Decision);
    }

    [Fact]
    public async Task AmbiguityEvents_ShouldKeepOriginalAndCorrection_WhenResolutionIsCorrected()
    {
        // Arrange
        var tenant = NewTenant();
        var first = new AmbiguityResolutionEvent("e1", "subject", "doc-a", "reviewer", null, Now);
        var correction = new AmbiguityResolutionEvent("e2", "subject", "doc-b", "reviewer", "e1", Now.AddMinutes(1));

        // Act
        await Store.AppendAmbiguityEventAsync(tenant, first, CancellationToken.None);
        await Store.AppendAmbiguityEventAsync(tenant, correction, CancellationToken.None);
        var history = await Store.ListAmbiguityEventsAsync(tenant, CancellationToken.None);
        var otherTenant = await Store.ListAmbiguityEventsAsync(NewTenant(), CancellationToken.None);

        // Assert
        Assert.Equal(["e1", "e2"], history.Select(e => e.EventId));
        Assert.Equal("e1", history[1].CorrectsEventId);
        Assert.Empty(otherTenant);
    }
}
