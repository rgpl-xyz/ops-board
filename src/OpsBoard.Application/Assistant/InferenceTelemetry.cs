using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace OpsBoard.Application.Assistant;

/// What is recorded about a call to a model provider: that it was made, how it
/// ended, how long it took and how many tokens it used. Never the instructions,
/// the data sent or the reply. Tags are a provider name, a model name and one
/// of a fixed set of outcomes, so no value grows with what users write.
public sealed class InferenceTelemetry : IDisposable
{
    /// The name of both the meter and the trace source.
    public const string Name = "OpsBoard.Inference";

    public const string Ok = "ok";
    public const string Cancelled = "cancelled";

    public const string Failed = "failed";

    private const int MaxModelNameLength = 128;

    // In seconds, from a fast local model to the longest a call is allowed.
    private static readonly InstrumentAdvice<double> Seconds = new()
    {
        HistogramBucketBoundaries = [0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 20, 30, 60, 120],
    };

    private readonly Counter<long> _calls;
    private readonly Histogram<double> _duration;

    public InferenceTelemetry()
    {
        Meter = new Meter(Name);
        Source = new ActivitySource(Name);
        _calls = Meter.CreateCounter<long>("opsboard.inference.calls", "{call}", "Calls to a model provider by outcome.");
        _duration = Meter.CreateHistogram("opsboard.inference.duration", "s", "Time one call to a model provider took.", advice: Seconds);
    }

    /// One instance per registration, so a test can listen to its own meter.
    public Meter Meter { get; }

    public ActivitySource Source { get; }

    /// Starts the span for one call. Null when nobody is listening, which costs nothing.
    public Activity? Start(string provider, string model)
    {
        var activity = Source.StartActivity("chat", ActivityKind.Client);
        activity?.SetTag("gen_ai.operation.name", "chat");
        activity?.SetTag("gen_ai.provider.name", provider);
        activity?.SetTag("gen_ai.request.model", model);
        return activity;
    }

    /// <param name="outcome"><see cref="Ok"/>, <see cref="Cancelled"/> (the caller went away, or the application's own
    /// deadline for the whole request passed), <see cref="Failed"/>, or the provider failure in snake case.</param>
    public void Record(Activity? activity, string provider, string model, string outcome, TimeSpan elapsed, InferenceResult? result = null)
    {
        KeyValuePair<string, object?>[] tags = [new("provider", provider), new("model", model), new("outcome", outcome)];
        _calls.Add(1, tags);
        _duration.Record(elapsed.TotalSeconds, tags);
        if (activity is null)
        {
            return;
        }

        if (result is not null)
        {
            // The provider names the model that answered; it is its text, so it is kept short.
            activity.SetTag("gen_ai.response.model", result.Model.Length <= MaxModelNameLength ? result.Model : result.Model[..MaxModelNameLength]);
            activity.SetTag("gen_ai.usage.input_tokens", result.InputTokens);
            activity.SetTag("gen_ai.usage.output_tokens", result.OutputTokens);
        }

        if (outcome != Ok)
        {
            activity.SetTag("error.type", outcome);
            activity.SetStatus(ActivityStatusCode.Error);
        }
    }

    public void Dispose()
    {
        Source.Dispose();
        Meter.Dispose();
    }
}
