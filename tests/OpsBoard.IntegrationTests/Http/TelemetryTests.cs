using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using OpsBoard.Api.Mcp;
using OpsBoard.Api.Telemetry;
using OpsBoard.Infrastructure.Persistence.Seed;
using OpsBoard.IntegrationTests.Fixtures;
using Xunit;
using static OpsBoard.IntegrationTests.Http.McpTestClient;

namespace OpsBoard.IntegrationTests.Http;

/// What the application tells a telemetry backend, and what it never does.
/// The backend here is a stand-in inside the test that keeps every byte it is
/// sent, so the tests read exactly what would leave the process.
[Collection("Postgres")]
[Trait("Category", "Http")]
public sealed class TelemetryTests(PostgresFixture fixture)
{
    private static readonly Guid Viewer = SeedIds.D(3, 5);

    [Fact]
    public async Task Nothing_listens_and_nothing_is_sent_until_an_endpoint_is_configured()
    {
        await using var factory = new OpsBoardWebApplicationFactory(fixture.ConnectionString);

        Assert.False(factory.Services.GetRequiredService<TelemetrySettings>().Enabled);
        Assert.Null(factory.Services.GetService<TracerProvider>());
        Assert.Null(factory.Services.GetService<MeterProvider>());
    }

    [Theory]
    [InlineData("Telemetry:Otlp:Endpoint", "collector:4318", "Telemetry:Otlp:Endpoint")]
    [InlineData("Telemetry:Otlp:Endpoint", "ftp://collector/", "Telemetry:Otlp:Endpoint")]
    [InlineData("Telemetry:Otlp:Endpoint", "https://collector.example/otlp?key=in-the-query", "Telemetry:Otlp:Endpoint")]
    [InlineData("Telemetry:Otlp:Protocol", "carrier-pigeon", "Telemetry:Otlp:Protocol")]
    public void A_mistaken_setting_stops_the_start_and_is_named_without_repeating_it(string key, string value, string named)
    {
        var values = new Dictionary<string, string?> { ["Telemetry:Otlp:Endpoint"] = "http://127.0.0.1:4318", [key] = value };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        var failure = Assert.Throws<InvalidOperationException>(() => TelemetrySettings.From(configuration));

        Assert.Contains(named, failure.Message);
        Assert.DoesNotContain(value, failure.Message);
    }

    [Theory]
    [InlineData(null, "http://collector:4318", "traces", "http://collector:4318/v1/traces")]
    [InlineData("", "http://collector:4318/", "metrics", "http://collector:4318/v1/metrics")]
    [InlineData("http/protobuf", "https://collector.example/otlp", "traces", "https://collector.example/otlp/v1/traces")]
    [InlineData("grpc", "http://collector:4317", "traces", "http://collector:4317/")]
    public void Each_signal_is_sent_to_its_own_address_under_the_endpoint(string? protocol, string endpoint, string signal, string expected)
    {
        var values = new Dictionary<string, string?> { ["Telemetry:Otlp:Endpoint"] = endpoint, ["Telemetry:Otlp:Protocol"] = protocol };

        var settings = TelemetrySettings.From(new ConfigurationBuilder().AddInMemoryCollection(values).Build());

        Assert.True(settings.Enabled);
        Assert.Equal("opsboard-api", settings.ServiceName);
        Assert.Equal(expected, settings.For(signal).AbsoluteUri);
    }

    [Fact]
    public async Task Spans_and_metrics_reach_the_endpoint_and_carry_no_token_argument_or_record_text()
    {
        await using var backend = await OtlpBackend.StartAsync();
        var token = NewToken();
        var wrongToken = NewToken();
        var settings = Settings(("telemetry-client", token, Viewer));
        settings["Telemetry:Otlp:Endpoint"] = backend.Url;
        settings["Assistant:Enabled"] = "true";
        settings["Assistant:Provider:Kind"] = "Fake";
        await using var factory = new OpsBoardWebApplicationFactory(fixture.ConnectionString, settings: settings);
        await SeedAsync(factory);
        var web = factory.CreateClient();
        await using var mcp = await ConnectAsync(factory, token);

        // One of everything that is instrumented: a tool call that works, one the
        // server refuses, a request without a valid token, a web request with a
        // search in its query, and a brief from the stand-in model provider.
        var found = Result(await CallAsync(mcp, "search_incidents", ("search", "Card payments failing")));
        Error(await CallAsync(mcp, "get_incident", ("incidentId", "not-an-id")));
        await web.SendAsync(Refused(wrongToken));
        await web.GetAsync("/api/incidents?search=needle-in-the-query");
        // What a caller chooses besides the body: a header, a query with no value, a
        // path that matches nothing, a tool that does not exist, and trace headers
        // that name a trace of its own and say "do not record me".
        await web.SendAsync(Chosen("/api/services?needle-alone-in-the-query", "needle-in-the-user-agent"));
        await web.GetAsync("/api/nowhere/needle-in-the-path");
        await Assert.ThrowsAnyAsync<Exception>(async () => await CallAsync(mcp, "needle_tool_name"));
        var untraced = Chosen("/api/organization", "plain-agent");
        untraced.Headers.TryAddWithoutValidation("traceparent", $"00-{CallersTraceId}-00f067aa0ba902b7-00");
        untraced.Headers.TryAddWithoutValidation("tracestate", "needle=in-the-trace-state");
        await web.SendAsync(untraced);
        var incident = found.GetProperty("items")[0].GetProperty("id").GetString();
        (await web.PostAsync($"/api/incidents/{incident}/assistant/brief", content: null)).EnsureSuccessStatusCode();

        Assert.True(factory.Services.GetRequiredService<TracerProvider>().ForceFlush(10_000));
        Assert.True(factory.Services.GetRequiredService<MeterProvider>().ForceFlush(10_000));
        var traces = backend.Received("traces");
        var metrics = backend.Received("metrics");

        // Only traces and metrics are sent. Logs hold failure messages and SQL, and stay here.
        Assert.Empty(backend.Signals.Except(["traces", "metrics"]));
        Assert.DoesNotContain(
            factory.Services.GetServices<ILoggerProvider>(),
            provider => provider.GetType().FullName!.Contains("OpenTelemetry", StringComparison.Ordinal));
        Assert.Contains("opsboard-api", traces);
        // Requests are there by their route, the one sent as "not to be traced" among them.
        Assert.Contains("/api/incidents", traces);
        Assert.Contains("/api/organization", traces);
        Assert.Contains("tools/call (unrecognized)", traces);
        Assert.Contains("rule-based", traces);
        Assert.Contains("tools/call search_incidents", traces);
        Assert.Contains("tools/call get_incident", traces);
        Assert.Contains("telemetry-client", traces);
        Assert.Contains("validation_failed", traces);
        Assert.Contains("gen_ai.usage.input_tokens", traces);
        Assert.Contains("opsboard.mcp.tool_calls", metrics);
        Assert.Contains("opsboard.mcp.tool_duration", metrics);
        Assert.Contains("opsboard.mcp.refusals", metrics);
        Assert.Contains("opsboard.inference.calls", metrics);
        Assert.Contains("opsboard.assistant.requests", metrics);
        Assert.Contains("http.server.request.duration", metrics);
        foreach (var sent in new[] { traces, metrics })
        {
            // No credential in any form, nothing a caller typed, nothing from a record.
            Assert.DoesNotContain(token, sent);
            Assert.DoesNotContain(wrongToken, sent);
            Assert.DoesNotContain(Sha256(token), sent, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Bearer", sent);
            Assert.DoesNotContain("needle-in-the-query", sent);
            Assert.DoesNotContain("not-an-id", sent);
            Assert.DoesNotContain("Card payments", sent);
            Assert.DoesNotContain("needle", sent);
            Assert.DoesNotContain(incident!, sent);
            Assert.DoesNotContain(Encoding.Latin1.GetString(Convert.FromHexString(CallersTraceId)), sent);
        }
    }

    [Fact]
    public async Task The_application_answers_the_same_when_the_endpoint_is_not_there()
    {
        var token = NewToken();
        var settings = Settings(("telemetry-client", token, Viewer));
        // Nothing listens on the discard port.
        settings["Telemetry:Otlp:Endpoint"] = "http://127.0.0.1:9";
        await using var factory = new OpsBoardWebApplicationFactory(fixture.ConnectionString, settings: settings);
        await SeedAsync(factory);
        await using var mcp = await ConnectAsync(factory, token);

        var health = await factory.CreateClient().GetAsync("/api/health");
        var page = Result(await CallAsync(mcp, "list_services", ("pageSize", 1)));
        // The export is tried and fails; the application goes on answering after it.
        factory.Services.GetRequiredService<TracerProvider>().ForceFlush(5_000);
        factory.Services.GetRequiredService<MeterProvider>().ForceFlush(5_000);
        var after = Result(await CallAsync(mcp, "list_services", ("pageSize", 1)));

        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.True(page.GetProperty("totalCount").GetInt32() > 0);
        Assert.Equal(page.GetProperty("totalCount").GetInt32(), after.GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task A_tool_call_is_measured_by_tool_client_and_outcome_and_by_nothing_else()
    {
        var token = NewToken();
        await using var factory = new OpsBoardWebApplicationFactory(
            fixture.ConnectionString,
            settings: Settings(("measured-client", token, Viewer)));
        await SeedAsync(factory);
        var telemetry = factory.Services.GetRequiredService<McpTelemetry>();
        var measured = new ConcurrentQueue<(string Instrument, Dictionary<string, string?> Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (ReferenceEquals(instrument.Meter, telemetry.Meter))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((i, _, tags, _) => measured.Enqueue((i.Name, ToDictionary(tags))));
        listener.SetMeasurementEventCallback<double>((i, _, tags, _) => measured.Enqueue((i.Name, ToDictionary(tags))));
        listener.Start();
        await using var mcp = await ConnectAsync(factory, token);

        Result(await CallAsync(mcp, "list_services"));
        Error(await CallAsync(mcp, "get_service", ("serviceId", Guid.NewGuid().ToString())));
        await Assert.ThrowsAnyAsync<Exception>(async () => await CallAsync(mcp, "a_tool_the_caller_made_up"));
        await factory.CreateClient().SendAsync(Refused(NewToken()));

        var calls = measured.Where(m => m.Instrument == "opsboard.mcp.tool_calls").Select(m => m.Tags).ToList();
        Assert.Equal(3, calls.Count);
        // A name the server does not define is never a tag, however it is spelled.
        Assert.Contains(calls, tags => tags["tool"] == McpTelemetry.Unrecognized && tags["outcome"] == "protocol_error");
        Assert.DoesNotContain(calls, tags => tags["tool"]!.Contains("made_up"));
        Assert.All(calls, tags => Assert.Equal(["client", "outcome", "tool"], tags.Keys.Order()));
        Assert.Contains(calls, tags => tags["tool"] == "list_services" && tags["outcome"] == "ok" && tags["client"] == "measured-client");
        Assert.Contains(calls, tags => tags["tool"] == "get_service" && tags["outcome"] == "unavailable");
        Assert.Equal(3, measured.Count(m => m.Instrument == "opsboard.mcp.tool_duration"));
        var refusal = Assert.Single(measured, m => m.Instrument == "opsboard.mcp.refusals");
        Assert.Equal("401", Assert.Single(refusal.Tags).Value);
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

    private const string CallersTraceId = "4bf92f3577b34da6a3ce929d0e0e4736";

    private static HttpRequestMessage Chosen(string path, string userAgent)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        return request;
    }

    private static HttpRequestMessage Refused(string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
        return request;
    }

    /// A stand-in for a telemetry backend: it accepts OTLP over HTTP on loopback
    /// and keeps what it is sent. The payloads are binary, with their names and
    /// values in them as plain text, which is all these tests look for.
    private sealed class OtlpBackend : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly ConcurrentQueue<(string Signal, byte[] Body)> _received = new();

        private OtlpBackend(WebApplication app) => _app = app;

        public string Url { get; private set; } = string.Empty;

        public static async Task<OtlpBackend> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
            var backend = new OtlpBackend(builder.Build());
            backend._app.MapPost("/v1/{signal}", async (string signal, HttpRequest request) =>
            {
                using var body = new MemoryStream();
                await request.Body.CopyToAsync(body);
                backend._received.Enqueue((signal, body.ToArray()));
                return Results.Ok();
            });
            await backend._app.StartAsync();
            backend.Url = backend._app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.First();
            return backend;
        }

        /// Every kind of signal that arrived, whether or not a test looks at it.
        public IEnumerable<string> Signals => _received.Select(sent => sent.Signal).Distinct();

        public string Received(string signal) =>
            string.Concat(_received.Where(sent => sent.Signal == signal).Select(sent => Encoding.Latin1.GetString(sent.Body)));

        public ValueTask DisposeAsync() => _app.DisposeAsync();
    }
}
