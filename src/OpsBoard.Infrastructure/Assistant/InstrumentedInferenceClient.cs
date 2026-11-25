using System.Diagnostics;
using OpsBoard.Application.Assistant;

namespace OpsBoard.Infrastructure.Assistant;

/// Wraps whichever provider client is configured and records each call. It
/// changes nothing about the call: the same request goes in, and the same
/// result or the same failure comes out.
public sealed class InstrumentedInferenceClient(IInferenceClient inner, InferenceTelemetry telemetry) : IInferenceClient
{
    public string ProviderName => inner.ProviderName;

    public string Model => inner.Model;

    public bool IsSimulated => inner.IsSimulated;

    public async Task<InferenceResult> CompleteAsync(InferenceRequest request, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        using var activity = telemetry.Start(inner.ProviderName, inner.Model);
        try
        {
            var result = await inner.CompleteAsync(request, cancellationToken);
            telemetry.Record(activity, inner.ProviderName, inner.Model, InferenceTelemetry.Ok, Stopwatch.GetElapsedTime(started), result);
            return result;
        }
        catch (InferenceFailedException failed)
        {
            telemetry.Record(activity, inner.ProviderName, inner.Model, Outcome(failed.Failure), Stopwatch.GetElapsedTime(started));
            throw;
        }
        catch (OperationCanceledException)
        {
            telemetry.Record(activity, inner.ProviderName, inner.Model, InferenceTelemetry.Cancelled, Stopwatch.GetElapsedTime(started));
            throw;
        }
        catch (Exception)
        {
            // Anything else is still a call that did not answer, and must not read as one that did.
            telemetry.Record(activity, inner.ProviderName, inner.Model, InferenceTelemetry.Failed, Stopwatch.GetElapsedTime(started));
            throw;
        }
    }

    /// A fixed word for each way a provider fails; the failure's message is never recorded.
    private static string Outcome(InferenceFailure failure) => failure switch
    {
        InferenceFailure.RateLimited => "rate_limited",
        InferenceFailure.Unavailable => "unavailable",
        InferenceFailure.TimedOut => "timed_out",
        InferenceFailure.InvalidResponse => "invalid_response",
        _ => InferenceTelemetry.Failed,
    };
}
