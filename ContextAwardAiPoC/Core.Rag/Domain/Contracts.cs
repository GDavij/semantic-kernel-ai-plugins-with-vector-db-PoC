namespace Core.Rag.Domain;

public enum AccessScope
{
    Tenant = 0,
    Project = 1,
    Private = 2
}

public enum DocumentStatus
{
    Active = 0,
    Superseded = 1
}

public sealed record DocumentChunk(
    string ChunkId,
    string DocumentId,
    int Version,
    int ChunkIndex,
    string TenantId,
    string ProjectId,
    string OwnerUserId,
    string DocumentType,
    DocumentStatus Status,
    AccessScope AccessScope,
    string Text,
    float[] Embedding);

/// <summary>Immutable authorization snapshot applied before any ranking happens.</summary>
public sealed record RetrievalFilter(
    string TenantId,
    string ProjectId,
    string UserId,
    IReadOnlyList<string> DocumentTypes,
    DocumentStatus Status = DocumentStatus.Active,
    AccessScope MaxAccessScope = AccessScope.Private);

public sealed record RetrievalResult(DocumentChunk Chunk, double Score);

public sealed record ProvenanceCitation(string DocumentId, int Version, int ChunkIndex, double Score);

public sealed record ContextAssembly(
    IReadOnlyList<RetrievalResult> Included,
    IReadOnlyList<ProvenanceCitation> Citations,
    int UsedCharacters,
    bool Refused);

public sealed record ProposalArtifact(
    string ProposalId,
    string Title,
    string Body,
    IReadOnlyList<string> EvidenceChunkIds);

public sealed record PolicyViolation(string Code, string Message);

public sealed record PolicyValidationResult(bool Passed, IReadOnlyList<PolicyViolation> Violations);

public sealed record AuditReceipt(
    string ReceiptId,
    string ProposalId,
    string ProposalHash,
    bool PolicyPassed,
    bool ApprovalRequired,
    string Decision,
    string Actor,
    DateTimeOffset RecordedAt);

public sealed record AmbiguityResolutionEvent(
    string EventId,
    string SubjectId,
    string Resolution,
    string ResolvedBy,
    string? CorrectsEventId,
    DateTimeOffset RecordedAt);

public sealed record Ambiguity(string SubjectId, IReadOnlyList<string> Candidates);

public interface IEmbedder
{
    int Dimensions { get; }

    float[] Embed(string text);
}

public interface IKnowledgeStore
{
    Task UpsertChunksAsync(IReadOnlyList<DocumentChunk> chunks, CancellationToken cancellationToken);

    Task SupersedeDocumentAsync(string tenantId, string documentId, int upToVersion, CancellationToken cancellationToken);

    Task<IReadOnlyList<RetrievalResult>> SearchHybridAsync(
        RetrievalFilter filter,
        string queryText,
        float[] queryEmbedding,
        int topK,
        CancellationToken cancellationToken);

    Task DeleteByTenantAsync(string tenantId, CancellationToken cancellationToken);
}
