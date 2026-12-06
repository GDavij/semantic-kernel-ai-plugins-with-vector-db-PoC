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

/// <summary>Workflow 4: chunk, embed, version and supersede previous versions.</summary>
public sealed class IncrementalIngestionWorkflow(IKnowledgeStore store, IEmbedder embedder, int wordsPerChunk = 40)
{
    private readonly Dictionary<string, int> _versions = [];

    public async Task<IngestionOutcome> IngestAsync(IngestionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Text);

        var key = $"{request.TenantId}/{request.DocumentId}";
        var previous = _versions.GetValueOrDefault(key);
        var version = previous + 1;

        var words = request.Text.Split([' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var chunks = words
            .Chunk(wordsPerChunk)
            .Select((window, index) =>
            {
                var text = string.Join(' ', window);
                return new DocumentChunk(
                    $"{request.DocumentId}:v{version}:c{index}",
                    request.DocumentId,
                    version,
                    index,
                    request.TenantId,
                    request.ProjectId,
                    request.OwnerUserId,
                    request.DocumentType,
                    DocumentStatus.Active,
                    request.AccessScope,
                    text,
                    embedder.Embed(text));
            })
            .ToArray();

        await store.UpsertChunksAsync(chunks, cancellationToken);
        if (previous > 0)
        {
            await store.SupersedeDocumentAsync(request.TenantId, request.DocumentId, previous, cancellationToken);
        }

        _versions[key] = version;
        return new IngestionOutcome(request.DocumentId, version, chunks.Length);
    }
}
