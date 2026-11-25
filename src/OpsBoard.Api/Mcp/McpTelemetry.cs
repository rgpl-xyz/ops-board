using System.Collections.Frozen;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using ModelContextProtocol.Server;

namespace OpsBoard.Api.Mcp;

/// What is recorded about the MCP endpoint: each tool call with its tool, its
/// client and how it ended, and each request refused for want of a valid token.
/// Never a token, an argument or a result. A tool is one of the server's own
/// names, a client is a name from configuration, and an outcome is one of a
/// fixed set, so no tag grows with what a caller sends.
public sealed class McpTelemetry : IDisposable
{
    /// The name of both the meter and the trace source.
    public const string Name = "OpsBoard.Mcp";

    /// Recorded in place of any tool name the server does not itself define.
    public const string Unrecognized = "(unrecognized)";

    // The tools this server defines, read from their declarations. A caller may
    // name any tool it likes; only one of these ever becomes a tag or a span name.
    private static readonly FrozenSet<string> Tools = new[] { typeof(IncidentTools), typeof(ServiceTools) }
        .SelectMany(type => type.GetMethods())
        .Select(method => method.GetCustomAttribute<McpServerToolAttribute>()?.Name)
        .OfType<string>()
        .ToFrozenSet(StringComparer.Ordinal);

    // In seconds, from a few milliseconds to the longest a call is allowed.
    private static readonly InstrumentAdvice<double> Seconds = new()
    {
        HistogramBucketBoundaries = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60],
    };

    private readonly Counter<long> _calls;
    private readonly Histogram<double> _duration;
    private readonly Counter<long> _refusals;

    public McpTelemetry()
    {
        Meter = new Meter(Name);
        Source = new ActivitySource(Name);
        _calls = Meter.CreateCounter<long>("opsboard.mcp.tool_calls", "{call}", "Tool calls by tool, client and outcome.");
        _duration = Meter.CreateHistogram("opsboard.mcp.tool_duration", "s", "Time one tool call took.", advice: Seconds);
        _refusals = Meter.CreateCounter<long>(
            "opsboard.mcp.refusals",
            "{request}",
            "Requests refused for want of a valid token, by the status they were answered with.");
    }

    public Meter Meter { get; }

    public ActivitySource Source { get; }

    /// Starts the span for one tool call. Null when nobody is listening.
    public Activity? StartTool(string tool, string client)
    {
        tool = Known(tool);
        var activity = Source.StartActivity($"tools/call {tool}");
        activity?.SetTag("mcp.method.name", "tools/call");
        activity?.SetTag("gen_ai.tool.name", tool);
        activity?.SetTag("opsboard.mcp.client", client);
        return activity;
    }

    public void RecordTool(Activity? activity, string tool, string client, string outcome, TimeSpan elapsed)
    {
        tool = Known(tool);
        KeyValuePair<string, object?>[] tags = [new("tool", tool), new("client", client), new("outcome", outcome)];
        _calls.Add(1, tags);
        _duration.Record(elapsed.TotalSeconds, tags);
        if (activity is null)
        {
            return;
        }

        activity.SetTag("opsboard.mcp.outcome", outcome);
        if (outcome != "ok")
        {
            activity.SetTag("error.type", outcome);
            activity.SetStatus(ActivityStatusCode.Error);
        }
    }

    /// <param name="answeredInFull">True for a 401; false for the 429 that follows once the minute's refusals are used up.</param>
    public void RecordRefusal(bool answeredInFull) =>
        _refusals.Add(1, new KeyValuePair<string, object?>("status", answeredInFull ? "401" : "429"));

    private static string Known(string tool) => Tools.Contains(tool) ? tool : Unrecognized;

    public void Dispose()
    {
        Source.Dispose();
        Meter.Dispose();
    }
}
