using Infra.Observability;
using Microsoft.Agents.AI.Workflows;

namespace Core.Rag.Maf.Scenarios;

/// <summary>Result of draining a run: the last checkpoint, an unanswered request (if the run paused) and the workflow output (if it finished).</summary>
internal sealed record Drained<TRequest, TResult>(CheckpointInfo? Checkpoint, TRequest? Pending, TResult? Result)
    where TRequest : class
    where TResult : class;

internal static class HumanLoopDrain
{
    /// <summary>
    /// Reads workflow events. Without a response the stream ends at the first pending request (pause); with a response it is
    /// sent to the first request found and the run continues until it finishes or pauses again.
    /// </summary>
    public static async Task<Drained<TRequest, TResult>> RunAsync<TRequest, TResponse, TResult>(
        StreamingRun run, TResponse? response, CancellationToken cancellationToken)
        where TRequest : class
        where TResponse : class
        where TResult : class
    {
        CheckpointInfo? last = null;
        TRequest? pending = null;
        TResult? result = null;
        var answered = false;
        var pausedAgain = false;

        await foreach (var workflowEvent in run.WatchStreamAsync(blockOnPendingRequest: response is not null, cancellationToken))
        {
            switch (workflowEvent)
            {
                case SuperStepCompletedEvent step when step.CompletionInfo?.Checkpoint is { } checkpoint:
                    last = checkpoint;
                    using (var saved = RagTelemetry.Source.StartActivity("checkpoint.saved"))
                    {
                        saved?.SetTag("checkpoint_id", checkpoint.CheckpointId);
                    }

                    if (pausedAgain)
                    {
                        // The answered run reached another pending request: its checkpoint is saved, so stop here.
                        return new Drained<TRequest, TResult>(last, pending, result);
                    }

                    break;
                case RequestInfoEvent requestInfo when requestInfo.Request.TryGetDataAs<TRequest>(out var request):
                    if (response is not null && !answered)
                    {
                        answered = true;
                        await run.SendResponseAsync(requestInfo.Request.CreateResponse(response));
                    }
                    else
                    {
                        pending = request;
                        pausedAgain = answered;
                    }

                    break;
                case WorkflowOutputEvent output when output.Data is TResult data:
                    result = data;
                    break;
                case WorkflowErrorEvent error:
                    throw new InvalidOperationException($"Workflow failed: {error.Data}");
            }
        }

        return new Drained<TRequest, TResult>(last, pending, result);
    }
}
