using System.Diagnostics;
using System.Diagnostics.Metrics;
using OpsBoard.Application.Assistant;
using OpsBoard.Infrastructure.Assistant;

namespace OpsBoard.IntegrationTests.Assistant;

/// What is recorded about a call to a model provider, whichever provider it
/// is: how it ended, how long it took and the tokens it used, and never what
/// was sent or what came back.
[Trait("Category", "Assistant")]
public sealed class InstrumentedInferenceClientTests
{
    private const string Instructions = "INSTRUCTIONS-THAT-MUST-NOT-BE-RECORDED";
    private const string Data = "DATA-THAT-MUST-NOT-BE-RECORDED";
    private const string Reply = "REPLY-THAT-MUST-NOT-BE-RECORDED";

    private static readonly InferenceRequest Request = new(Instructions, Data, "schema", "{}", 100);

    [Fact]
    public async Task A_call_that_answers_is_recorded_with_its_tokens_and_none_of_its_text()
    {
        using var recorded = new Recording();
        var client = new InstrumentedInferenceClient(new Stub(() => new InferenceResult(Reply, "served-model", 120, 30)), recorded.Telemetry);

        var result = await client.CompleteAsync(Request, CancellationToken.None);

        Assert.Equal(Reply, result.Content);
        var span = Assert.Single(recorded.Spans);
        Assert.Equal("chat", span.OperationName);
        Assert.Equal(ActivityKind.Client, span.Kind);
        Assert.Equal("stub provider", span.GetTagItem("gen_ai.provider.name"));
        Assert.Equal("configured-model", span.GetTagItem("gen_ai.request.model"));
        Assert.Equal("served-model", span.GetTagItem("gen_ai.response.model"));
        Assert.Equal(120, span.GetTagItem("gen_ai.usage.input_tokens"));
        Assert.Equal(30, span.GetTagItem("gen_ai.usage.output_tokens"));
        Assert.Equal(ActivityStatusCode.Unset, span.Status);
        Assert.Equal(["ok"], recorded.Outcomes("opsboard.inference.calls"));
        Assert.Equal(["ok"], recorded.Outcomes("opsboard.inference.duration"));
        Assert.DoesNotContain(recorded.Everything(), text => text.Contains("MUST-NOT-BE-RECORDED"));
    }

    [Theory]
    [InlineData(InferenceFailure.RateLimited, "rate_limited")]
    [InlineData(InferenceFailure.Unavailable, "unavailable")]
    [InlineData(InferenceFailure.TimedOut, "timed_out")]
    [InlineData(InferenceFailure.InvalidResponse, "invalid_response")]
    public async Task A_failure_passes_through_unchanged_and_is_recorded_as_one_fixed_word(InferenceFailure failure, string outcome)
    {
        using var recorded = new Recording();
        var thrown = new InferenceFailedException(failure, "A message that names HOST-THAT-MUST-NOT-BE-RECORDED.");
        var client = new InstrumentedInferenceClient(new Stub(() => throw thrown), recorded.Telemetry);

        var caught = await Assert.ThrowsAsync<InferenceFailedException>(() => client.CompleteAsync(Request, CancellationToken.None));

        Assert.Same(thrown, caught);
        var span = Assert.Single(recorded.Spans);
        Assert.Equal(ActivityStatusCode.Error, span.Status);
        Assert.Equal(outcome, span.GetTagItem("error.type"));
        Assert.Equal([outcome], recorded.Outcomes("opsboard.inference.calls"));
        Assert.DoesNotContain(recorded.Everything(), text => text.Contains("MUST-NOT-BE-RECORDED"));
    }

    [Fact]
    public async Task A_cancelled_call_is_recorded_as_cancelled_and_still_cancels()
    {
        using var recorded = new Recording();
        var client = new InstrumentedInferenceClient(new Stub(() => throw new OperationCanceledException()), recorded.Telemetry);

        await Assert.ThrowsAsync<OperationCanceledException>(() => client.CompleteAsync(Request, CancellationToken.None));

        Assert.Equal(["cancelled"], recorded.Outcomes("opsboard.inference.calls"));
    }

    [Fact]
    public async Task Any_other_failure_passes_through_and_does_not_read_as_a_call_that_answered()
    {
        using var recorded = new Recording();
        var thrown = new IOException("The connection was reset by HOST-THAT-MUST-NOT-BE-RECORDED.");
        var client = new InstrumentedInferenceClient(new Stub(() => throw thrown), recorded.Telemetry);

        var caught = await Assert.ThrowsAsync<IOException>(() => client.CompleteAsync(Request, CancellationToken.None));

        Assert.Same(thrown, caught);
        Assert.Equal(ActivityStatusCode.Error, Assert.Single(recorded.Spans).Status);
        Assert.Equal(["failed"], recorded.Outcomes("opsboard.inference.calls"));
        Assert.DoesNotContain(recorded.Everything(), text => text.Contains("MUST-NOT-BE-RECORDED"));
    }

    [Fact]
    public async Task With_nobody_listening_the_call_is_made_just_the_same()
    {
        using var telemetry = new InferenceTelemetry();
        var client = new InstrumentedInferenceClient(new Stub(() => new InferenceResult(Reply, "served-model", 1, 1)), telemetry);

        var result = await client.CompleteAsync(Request, CancellationToken.None);

        Assert.Equal(Reply, result.Content);
        Assert.Equal("stub provider", client.ProviderName);
        Assert.True(client.IsSimulated);
    }

    /// Listens to one telemetry instance and keeps what it emits.
    private sealed class Recording : IDisposable
    {
        private readonly ActivityListener _spans;
        private readonly MeterListener _meters = new();
        private readonly List<(string Instrument, Dictionary<string, string?> Tags)> _measured = [];

        public Recording()
        {
            Telemetry = new InferenceTelemetry();
            _spans = new ActivityListener
            {
                ShouldListenTo = source => ReferenceEquals(source, Telemetry.Source),
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = Spans.Add,
            };
            ActivitySource.AddActivityListener(_spans);
            _meters.InstrumentPublished = (instrument, listener) =>
            {
                if (ReferenceEquals(instrument.Meter, Telemetry.Meter))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _meters.SetMeasurementEventCallback<long>((i, _, tags, _) => _measured.Add((i.Name, ToDictionary(tags))));
            _meters.SetMeasurementEventCallback<double>((i, _, tags, _) => _measured.Add((i.Name, ToDictionary(tags))));
            _meters.Start();
        }

        public InferenceTelemetry Telemetry { get; }

        public List<Activity> Spans { get; } = [];

        public IEnumerable<string?> Outcomes(string instrument) =>
            _measured.Where(m => m.Instrument == instrument).Select(m => m.Tags["outcome"]);

        /// Every name and value that was emitted, as text.
        public IEnumerable<string> Everything() =>
            Spans.SelectMany(span => span.TagObjects.Select(tag => $"{tag.Key}={tag.Value}").Append(span.DisplayName))
                .Concat(_measured.SelectMany(m => m.Tags.Select(tag => $"{tag.Key}={tag.Value}")));

        public void Dispose()
        {
            _spans.Dispose();
            _meters.Dispose();
            Telemetry.Dispose();
        }

        private static Dictionary<string, string?> ToDictionary(ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var result = new Dictionary<string, string?>();
            foreach (var tag in tags)
            {
                result[tag.Key] = tag.Value?.ToString();
            }

            return result;
        }
    }

    private sealed class Stub(Func<InferenceResult> answer) : IInferenceClient
    {
        public string ProviderName => "stub provider";

        public string Model => "configured-model";

        public bool IsSimulated => true;

        public Task<InferenceResult> CompleteAsync(InferenceRequest request, CancellationToken cancellationToken)
        {
            try
            {
                return Task.FromResult(answer());
            }
            catch (Exception error)
            {
                return Task.FromException<InferenceResult>(error);
            }
        }
    }
}
