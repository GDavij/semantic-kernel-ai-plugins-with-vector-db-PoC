using Core.Rag.Domain;

namespace Core.Rag.Workflows;

/// <summary>Workflow 5: ambiguity detection and append-only resolution with corrections.</summary>
public sealed class AmbiguityResolutionWorkflow(TimeProvider timeProvider, double tieMargin = 0.05)
{
    private readonly List<AmbiguityResolutionEvent> _events = [];

    public IReadOnlyList<AmbiguityResolutionEvent> History => _events.AsReadOnly();

    public Ambiguity? Detect(string subjectId, IReadOnlyList<RetrievalResult> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        if (results.Count < 2)
        {
            return null;
        }

        var ordered = results.OrderByDescending(r => r.Score).ToArray();
        var candidates = ordered
            .Where(r => ordered[0].Score - r.Score <= tieMargin)
            .Select(r => r.Chunk.DocumentId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        return candidates.Length > 1 ? new Ambiguity(subjectId, candidates) : null;
    }

    public AmbiguityResolutionEvent Resolve(string subjectId, string resolution, string resolvedBy)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resolution);
        return Append(subjectId, resolution, resolvedBy, correctsEventId: null);
    }

    public AmbiguityResolutionEvent Correct(string eventId, string resolution, string resolvedBy)
    {
        var original = _events.FirstOrDefault(e => e.EventId == eventId)
            ?? throw new InvalidOperationException($"Event '{eventId}' does not exist.");
        return Append(original.SubjectId, resolution, resolvedBy, eventId);
    }

    public AmbiguityResolutionEvent? CurrentResolution(string subjectId)
    {
        var corrected = _events.Where(e => e.CorrectsEventId is not null).Select(e => e.CorrectsEventId!).ToHashSet();
        return _events.LastOrDefault(e => e.SubjectId == subjectId && !corrected.Contains(e.EventId));
    }

    private AmbiguityResolutionEvent Append(string subjectId, string resolution, string resolvedBy, string? correctsEventId)
    {
        var resolutionEvent = new AmbiguityResolutionEvent(
            Guid.CreateVersion7().ToString(), subjectId, resolution, resolvedBy, correctsEventId, timeProvider.GetUtcNow());
        _events.Add(resolutionEvent);
        return resolutionEvent;
    }
}
