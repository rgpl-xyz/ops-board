using System.Diagnostics;
using OpenTelemetry;
using OpenTelemetry.Context.Propagation;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using OpsBoard.Api.Mcp;
using OpsBoard.Application.Assistant;

namespace OpsBoard.Api.Telemetry;

/// The `Telemetry` configuration section. Nothing is exported, and no exporter
/// exists, unless `Telemetry:Otlp:Endpoint` names where to send. A mistake in
/// the section stops the start and names the setting.
public sealed record TelemetrySettings(Uri? OtlpEndpoint, OtlpExportProtocol Protocol, string ServiceName)
{
    private const string DefaultServiceName = "opsboard-api";

    public static TelemetrySettings Off { get; } = new(null, OtlpExportProtocol.HttpProtobuf, DefaultServiceName);

    public bool Enabled => OtlpEndpoint is not null;

    public static TelemetrySettings From(IConfiguration configuration)
    {
        var section = configuration.GetSection("Telemetry");
        var endpointText = section["Otlp:Endpoint"];
        if (string.IsNullOrWhiteSpace(endpointText))
        {
            return Off;
        }

        // The value is never echoed back. A query is refused because each signal's
        // path is added to the end of this address, which a query would break.
        if (!Uri.TryCreate(endpointText, UriKind.Absolute, out var endpoint)
            || (endpoint.Scheme != Uri.UriSchemeHttp && endpoint.Scheme != Uri.UriSchemeHttps)
            || endpoint.Query.Length > 0
            || endpoint.Fragment.Length > 0)
        {
            throw new InvalidOperationException("Telemetry:Otlp:Endpoint must be an absolute http or https URL without a query.");
        }

        var protocolText = section["Otlp:Protocol"];
        var protocol = string.IsNullOrWhiteSpace(protocolText) || protocolText == "http/protobuf"
            ? OtlpExportProtocol.HttpProtobuf
            : protocolText == "grpc"
                ? OtlpExportProtocol.Grpc
                : throw new InvalidOperationException("Telemetry:Otlp:Protocol must be http/protobuf or grpc.");
        var serviceName = section["ServiceName"];
        return new TelemetrySettings(endpoint, protocol, string.IsNullOrWhiteSpace(serviceName) ? DefaultServiceName : serviceName);
    }

    /// Where one signal is sent. Over HTTP each signal has a path of its own under
    /// the endpoint; over gRPC all of them share the endpoint.
    public Uri For(string signal)
    {
        var endpoint = OtlpEndpoint ?? throw new InvalidOperationException("Telemetry is off.");
        return Protocol == OtlpExportProtocol.Grpc
            ? endpoint
            : new Uri($"{endpoint.AbsoluteUri.TrimEnd('/')}/v1/{signal}");
    }
}

public static class TelemetryRegistration
{
    /// Sends traces and metrics to an OTLP endpoint when one is configured. The
    /// instruments themselves always exist and cost next to nothing unread; this
    /// only decides whether anything listens to them and ships what it hears.
    ///
    /// Each signal gets an exporter of its own, on purpose. The shorthand that
    /// sets up every signal at once also ships logs, and this application's logs
    /// hold failure messages and SQL that are not meant to leave it. The MCP
    /// SDK's own spans and the spans of outgoing HTTP calls are likewise left
    /// out: only the two sources named here are listened to.
    public static IServiceCollection AddOpsBoardTelemetry(this IServiceCollection services, TelemetrySettings settings, string commit)
    {
        services.AddSingleton(settings);
        if (!settings.Enabled)
        {
            return services;
        }

        // A caller's own trace headers are not believed: see NoInboundTraceContext. The
        // instrumentation reads them a second time through the SDK's own propagator,
        // so that one is emptied as well.
        services.AddSingleton<DistributedContextPropagator, NoInboundTraceContext>();
        Sdk.SetDefaultTextMapPropagator(new CompositeTextMapPropagator([]));
        services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(settings.ServiceName, serviceVersion: commit))
            .WithTracing(tracing => tracing
                .SetSampler(new AlwaysOnSampler())
                .AddAspNetCoreInstrumentation()
                .AddSource(McpTelemetry.Name, InferenceTelemetry.Name)
                .AddProcessor(new RequestSpanScrubber())
                .AddOtlpExporter(exporter =>
                {
                    exporter.Protocol = settings.Protocol;
                    exporter.Endpoint = settings.For("traces");
                }))
            .WithMetrics(metrics => metrics
                .AddAspNetCoreInstrumentation()
                .AddMeter(AssistantMetrics.MeterName, McpTelemetry.Name, InferenceTelemetry.Name)
                .AddOtlpExporter(exporter =>
                {
                    exporter.Protocol = settings.Protocol;
                    exporter.Endpoint = settings.For("metrics");
                }));
        return services;
    }
}

/// Removes from a request's span what the caller chose and nobody needs: the
/// User-Agent, the Host it named, the path as typed and the query string. What
/// is left says which route was hit, how and with what result. A route template
/// such as /api/incidents/{id} is kept; the id in the address is not.
internal sealed class RequestSpanScrubber : BaseProcessor<Activity>
{
    private static readonly string[] CallerChosen =
    [
        "user_agent.original",
        "server.address",
        "server.port",
        "url.path",
        "url.query",
        "http.request.method_original",
    ];

    public override void OnEnd(Activity activity)
    {
        if (activity.Kind != ActivityKind.Server)
        {
            return;
        }

        foreach (var tag in CallerChosen)
        {
            activity.SetTag(tag, null);
        }

        activity.TraceStateString = null;
    }
}

/// Reads no trace context from a request. A caller could otherwise pick the
/// trace its spans join, attach text to them, or mark its own requests as not
/// to be traced. Nothing calls this application from inside a trace of the
/// operator's own, so there is nothing to continue.
internal sealed class NoInboundTraceContext : DistributedContextPropagator
{
    public override IReadOnlyCollection<string> Fields => [];

    public override void Inject(Activity? activity, object? carrier, PropagatorSetterCallback? setter)
    {
    }

    public override void ExtractTraceIdAndState(
        object? carrier,
        PropagatorGetterCallback? getter,
        out string? traceId,
        out string? traceState)
    {
        traceId = null;
        traceState = null;
    }

    public override IEnumerable<KeyValuePair<string, string?>>? ExtractBaggage(object? carrier, PropagatorGetterCallback? getter) => null;
}
