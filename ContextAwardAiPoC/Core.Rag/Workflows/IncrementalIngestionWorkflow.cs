using Core.Rag.Domain;

namespace Core.Rag.Workflows;

public sealed record IngestionRequest(
    string TenantId,
    string ProjectId,
    string OwnerUserId,
    string DocumentId,
    string DocumentType,
    AccessScope AccessScope,
    string Text);

public sealed record IngestionOutcome(string DocumentId, int Version, int ChunkCount);

/// <summary>Thread-safe per-document version ledger: reserving a version is atomic, committing is explicit.</summary>
public sealed class DocumentVersionLedger
{
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _committed = [];
    private readonly Dictionary<string, int> _reserved = [];

    public static string Key(string tenantId, string documentId) => $"{tenantId}/{documentId}";

    public int Committed(string key)
    {
        lock (_gate)
        {
            return _committed.GetValueOrDefault(key);
        }
    }

    /// <summary>Returns the next unused version number; concurrent callers never receive the same number.</summary>
    public int Reserve(string key)
    {
        lock (_gate)
        {
            var next = Math.Max(_committed.GetValueOrDefault(key), _reserved.GetValueOrDefault(key)) + 1;
            _reserved[key] = next;
            return next;
        }
    }

    public void Commit(string key, int version)
    {
        lock (_gate)
        {
            _committed[key] = Math.Max(_committed.GetValueOrDefault(key), version);
        }
    }
}

/// <summary>Deterministic chunking shared by the plain workflow and the Agent Framework scenarios.</summary>
public static class DocumentChunker
{
    public static IReadOnlyList<string> Split(string text, int wordsPerChunk)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(wordsPerChunk);
        var words = text.Split([' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries);
        return words.Chunk(wordsPerChunk).Select(window => string.Join(' ', window)).ToArray();
    }

    public static DocumentChunk Build(IngestionRequest request, int version, int index, string text, float[] embedding, DocumentStatus status = DocumentStatus.Active) =>
        new(
            $"{request.DocumentId}:v{version}:c{index}",
            request.DocumentId,
            version,
            index,
            request.TenantId,
            request.ProjectId,
            request.OwnerUserId,
            request.DocumentType,
            status,
            request.AccessScope,
            text,
            embedding);
}

/// <summary>Workflow 4: chunk, embed, version and supersede previous versions.</summary>
public sealed class IncrementalIngestionWorkflow(IKnowledgeStore store, IEmbedder embedder, int wordsPerChunk = 40, DocumentVersionLedger? ledger = null)
{
    private readonly DocumentVersionLedger _ledger = ledger ?? new DocumentVersionLedger();

    public async Task<IngestionOutcome> IngestAsync(IngestionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Text);

        var key = DocumentVersionLedger.Key(request.TenantId, request.DocumentId);
        var previous = _ledger.Committed(key);
        var version = _ledger.Reserve(key);

        var chunks = DocumentChunker.Split(request.Text, wordsPerChunk)
            .Select((text, index) => DocumentChunker.Build(request, version, index, text, embedder.Embed(text)))
            .ToArray();

        await store.UpsertChunksAsync(chunks, cancellationToken);
        if (previous > 0)
        {
            await store.SupersedeDocumentAsync(request.TenantId, request.DocumentId, previous, cancellationToken);
        }

        _ledger.Commit(key, version);
        return new IngestionOutcome(request.DocumentId, version, chunks.Length);
    }
}
