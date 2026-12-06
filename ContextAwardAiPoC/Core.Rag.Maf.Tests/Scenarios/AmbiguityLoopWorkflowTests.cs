using Core.Rag.Domain;
using Core.Rag.Maf.Scenarios;
using Core.Rag.Workflows;

namespace Core.Rag.Maf.Tests.Scenarios;

public sealed class AmbiguityLoopWorkflowTests : IDisposable
{
    private readonly DirectoryInfo _directory = Harness.TempDirectory();

    public void Dispose() => _directory.Delete(recursive: true);

    private static AmbiguityResolutionWorkflow NewResolution(SequentialIds ids) => new(new FixedTimeProvider(), tieMargin: 0.05, eventIdFactory: ids.Next);

    private static AmbiguityAnswer KeepFirst(AmbiguityQuestion q) => new([q.Candidates[0]], "alice");

    private static AmbiguityAnswer KeepFirstTwo(AmbiguityQuestion q) => new([.. q.Candidates.Take(2)], "alice");

    private static AmbiguityAnswer KeepAll(AmbiguityQuestion q) => new(q.Candidates, "alice");

    [Fact]
    public async Task Run_ShouldConverge_WhenSecondRoundNarrowsTiedCandidates()
    {
        // Arrange
        var (store, embedder, dataset) = await Harness.SeedAsync(tenants: 1, documentsPerTopic: 4);
        var workflow = new AmbiguityLoopWorkflow(store, embedder, NewResolution(new SequentialIds("e")), _directory);

        // Act: keep two of the tied candidates first, then one.
        var rounds = 0;
        var result = await workflow.RunAsync(Harness.Request(dataset.Queries[0]), q => ++rounds == 1 ? KeepFirstTwo(q) : KeepFirst(q), Harness.Token());

        // Assert
        Assert.Equal(AmbiguityStatus.Resolved, result.Status);
        Assert.Equal(2, result.Rounds);
        Assert.Single(result.Citations);
        Assert.Equal(2, workflow.History.Count);
    }

    [Fact]
    public async Task Run_ShouldNeedHuman_WhenRoundLimitIsReached()
    {
        // Arrange
        var (store, embedder, dataset) = await Harness.SeedAsync(tenants: 1, documentsPerTopic: 4);
        var workflow = new AmbiguityLoopWorkflow(store, embedder, NewResolution(new SequentialIds("e")), _directory, maxRounds: 3);

        // Act
        var result = await workflow.RunAsync(Harness.Request(dataset.Queries[0]), KeepAll, Harness.Token());

        // Assert
        Assert.Equal(AmbiguityStatus.NeedsHuman, result.Status);
        Assert.Equal(3, result.Rounds);
        Assert.True(result.RemainingCandidates.Count > 1);
    }

    [Fact]
    public async Task Run_ShouldFinishWithoutPause_WhenEvidenceIsNotAmbiguous()
    {
        // Arrange: a single document per topic has no tie.
        var (store, embedder, dataset) = await Harness.SeedAsync(tenants: 1, documentsPerTopic: 1);
        var workflow = new AmbiguityLoopWorkflow(store, embedder, NewResolution(new SequentialIds("e")), _directory);

        // Act
        var outcome = await workflow.StartAsync(Harness.Request(dataset.Queries[0]), Harness.Token());

        // Assert
        var completed = Assert.IsType<LoopCompleted>(outcome);
        Assert.Equal(AmbiguityStatus.Resolved, completed.Result.Status);
        Assert.Equal(0, completed.Result.Rounds);
        Assert.Empty(workflow.History);
    }

    [Fact]
    public async Task Resume_ShouldKeepRoundCounter_WhenCheckpointRestoredMidCycle()
    {
        // Arrange
        var (store, embedder, dataset) = await Harness.SeedAsync(tenants: 1, documentsPerTopic: 4);
        var resolution = NewResolution(new SequentialIds("e"));
        var first = Assert.IsType<AwaitingClarification>(
            await new AmbiguityLoopWorkflow(store, embedder, resolution, _directory).StartAsync(Harness.Request(dataset.Queries[0]), Harness.Token()));

        // Act: a new workflow instance and manager answer with "keep all", which must open round 2 (not round 1 again).
        var second = await new AmbiguityLoopWorkflow(store, embedder, resolution, _directory).ResumeAsync(first.Checkpoint, KeepAll(first.Question), Harness.Token());

        // Assert
        Assert.Equal(1, first.Question.Round);
        var waiting = Assert.IsType<AwaitingClarification>(second);
        Assert.Equal(2, waiting.Question.Round);
    }

    [Fact]
    public async Task Run_ShouldAppendOnly_WhenRoundsRecordResolutions()
    {
        // Arrange
        var (store, embedder, dataset) = await Harness.SeedAsync(tenants: 1, documentsPerTopic: 4);
        var workflow = new AmbiguityLoopWorkflow(store, embedder, NewResolution(new SequentialIds("e")), _directory);
        var seen = new List<AmbiguityResolutionEvent>();

        // Act
        await workflow.RunAsync(Harness.Request(dataset.Queries[0]), q =>
        {
            seen.AddRange(workflow.History);
            return KeepFirstTwo(q) with { KeepDocumentIds = [.. q.Candidates.Take(Math.Max(1, q.Candidates.Count - 1))] };
        }, Harness.Token());

        // Assert: every previously observed event is still present, unchanged and in the same position.
        var final = workflow.History;
        for (var i = 0; i < Math.Min(seen.Count, final.Count); i++)
        {
            Assert.Contains(final, e => e == seen[i]);
        }

        Assert.Equal(final.Select(e => e.EventId).Distinct().Count(), final.Count);
    }

    [Fact]
    public void Correct_ShouldAppendNewEventAndUpdateCurrent_WhenResolutionIsCorrected()
    {
        // Arrange
        var resolution = NewResolution(new SequentialIds("e"));
        var original = resolution.Resolve("subject-1", "doc-a", "alice");

        // Act
        var correction = resolution.Correct(original.EventId, "doc-b", "bob");

        // Assert
        Assert.Equal(2, resolution.History.Count);
        Assert.Equal(original, resolution.History[0]);
        Assert.Equal(original.EventId, correction.CorrectsEventId);
        Assert.Equal(correction, resolution.CurrentResolution("subject-1"));
    }

    [Fact]
    public async Task Append_ShouldKeepEveryEvent_WhenResolvedConcurrently()
    {
        // Arrange (G4)
        var resolution = NewResolution(new SequentialIds("e"));

        // Act
        await Task.WhenAll(Enumerable.Range(0, 200).Select(i => Task.Run(() => resolution.Resolve($"s-{i}", "doc", "alice"))));

        // Assert
        Assert.Equal(200, resolution.History.Count);
        Assert.Equal(200, resolution.History.Select(e => e.EventId).Distinct().Count());
    }

    [Fact]
    public async Task Append_ShouldKeepEveryReceipt_WhenAuditLogIsUsedConcurrently()
    {
        // Arrange (G4)
        var log = new AuditLog();
        var receipt = new AuditReceipt("r", "p", "h", true, true, "approved", "a", new FixedTimeProvider().GetUtcNow());

        // Act
        await Task.WhenAll(Enumerable.Range(0, 200).Select(_ => Task.Run(() => log.Append(receipt))));

        // Assert
        Assert.Equal(200, log.Receipts.Count);
    }

    [Fact]
    public async Task Run_ShouldEmitDetectedResolvedAndRoundsSpansWithTags_WhenLoopConverges()
    {
        // Arrange
        var (store, embedder, dataset) = await Harness.SeedAsync(tenants: 1, documentsPerTopic: 4);
        var workflow = new AmbiguityLoopWorkflow(store, embedder, NewResolution(new SequentialIds("e")), _directory);
        using var spans = new SpanCollector();

        // Act
        await workflow.RunAsync(Harness.Request(dataset.Queries[0]), KeepFirst, Harness.Token());

        // Assert
        var detected = Assert.Single(spans.Named("ambiguity.detected"));
        Assert.Equal(ProposalIdentity.For(dataset.Queries[0].Text), detected.GetTagItem("subject"));
        Assert.True(Convert.ToInt32(detected.GetTagItem("candidates")) > 1);
        var resolved = Assert.Single(spans.Named("ambiguity.resolved"));
        Assert.Equal("alice", resolved.GetTagItem("resolved_by"));
        Assert.Equal("none", resolved.GetTagItem("corrects"));
        Assert.Contains(spans.Named("ambiguity.rounds"), s => Convert.ToInt32(s.GetTagItem("rounds")) == 1);
        Assert.NotEmpty(spans.Named("checkpoint.saved"));
    }
}
