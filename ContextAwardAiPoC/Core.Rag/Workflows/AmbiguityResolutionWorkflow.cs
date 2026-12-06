using Core.Rag.Domain;

namespace Core.Rag.Workflows;

/// <summary>Workflow 5: ambiguity detection and append-only resolution with corrections.</summary>
public sealed class AmbiguityResolutionWorkflow(TimeProvider timeProvider, double tieMargin = 0.05, Func<string>? eventIdFactory = null)
{
    private readonly object _gate = new();
    private readonly Func<string> _eventIdFactory = eventIdFactory ?? (() => Guid.CreateVersion7().ToString());
    private readonly List<AmbiguityResolutionEvent> _events = [];

    /// <summary>Snapshot of the append-only history.</summary>
    public IReadOnlyList<AmbiguityResolutionEvent> History
    {
        get
        {
            lock (_gate)
            {
                return [.. _events];
            }
        }
    }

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
        AmbiguityResolutionEvent? original;
        lock (_gate)
        {
            original = _events.FirstOrDefault(e => e.EventId == eventId);
        }

        return original is null
            ? throw new InvalidOperationException($"Event '{eventId}' does not exist.")
            : Append(original.SubjectId, resolution, resolvedBy, eventId);
    }

    public AmbiguityResolutionEvent? CurrentResolution(string subjectId)
    {
        var snapshot = History;
        var corrected = snapshot.Where(e => e.CorrectsEventId is not null).Select(e => e.CorrectsEventId!).ToHashSet();
        return snapshot.LastOrDefault(e => e.SubjectId == subjectId && !corrected.Contains(e.EventId));
    }

    private AmbiguityResolutionEvent Append(string subjectId, string resolution, string resolvedBy, string? correctsEventId)
    {
        var resolutionEvent = new AmbiguityResolutionEvent(
            _eventIdFactory(), subjectId, resolution, resolvedBy, correctsEventId, timeProvider.GetUtcNow());
        lock (_gate)
        {
            _events.Add(resolutionEvent);
        }

        return resolutionEvent;
    }
}
