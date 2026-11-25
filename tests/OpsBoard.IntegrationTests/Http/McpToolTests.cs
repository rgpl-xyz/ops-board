using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ModelContextProtocol.Client;
using Microsoft.Extensions.Logging;
using OpsBoard.Application.Identity;
using OpsBoard.Application.Services;
using OpsBoard.Domain.Entities;
using OpsBoard.Infrastructure.Persistence.Seed;
using OpsBoard.IntegrationTests.Fixtures;
using Xunit;
using static OpsBoard.IntegrationTests.Http.McpTestClient;

namespace OpsBoard.IntegrationTests.Http;

/// What the MCP tools return. Each one is the same read the web API offers, for
/// the same caller, with its size bounded and its failures given a code.
[Collection("Postgres")]
[Trait("Category", "Http")]
public sealed class McpToolTests(PostgresFixture fixture)
{
    /// Seeded user 5 is a Viewer: reading needs no more than the lowest role.
    private static readonly Guid Viewer = SeedIds.D(3, 5);

    [Fact]
    public async Task The_server_offers_only_read_tools_and_declares_what_each_returns()
    {
        var (factory, mcp, _) = await StartAsync();
        await using var _f = factory;
        await using var _m = mcp;

        var tools = await mcp.ListToolsAsync();

        Assert.Equal(
            [
                "find_related_incidents",
                "get_incident",
                "get_incident_timeline",
                "get_service",
                "list_services",
                "search_incidents",
            ],
            tools.Select(tool => tool.Name).Order());
        Assert.All(tools, tool =>
        {
            var annotations = tool.ProtocolTool.Annotations;
            Assert.True(annotations?.ReadOnlyHint, $"{tool.Name} must be marked read-only.");
            Assert.True(annotations?.IdempotentHint, $"{tool.Name} must be marked idempotent.");
            Assert.False(annotations?.DestructiveHint ?? true, $"{tool.Name} must be marked non-destructive.");
            Assert.False(annotations?.OpenWorldHint ?? true, $"{tool.Name} reads this application only.");
            Assert.NotNull(tool.ProtocolTool.OutputSchema);
            Assert.False(string.IsNullOrWhiteSpace(tool.Description));
        });
    }

    [Fact]
    public async Task Search_returns_the_same_incidents_as_the_web_API_a_page_at_a_time()
    {
        var (factory, mcp, web) = await StartAsync();
        await using var _f = factory;
        await using var _m = mcp;
        var expected = await web.GetFromJsonAsync<JsonElement>("/api/incidents?status=Resolved&pageSize=5&page=2");

        var page = Result(await CallAsync(mcp, "search_incidents", ("status", "Resolved"), ("pageSize", 5), ("page", 2)));

        Assert.Equal(expected.GetProperty("totalCount").GetInt32(), page.GetProperty("totalCount").GetInt32());
        Assert.Equal(2, page.GetProperty("page").GetInt32());
        Assert.Equal(
            expected.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetString()),
            page.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetString()));
        Assert.All(
            page.GetProperty("items").EnumerateArray(),
            item => Assert.Equal("Resolved", item.GetProperty("status").GetString()));
    }

    [Fact]
    public async Task Every_result_holds_each_property_its_declared_shape_requires_empty_ones_included()
    {
        var (factory, mcp, web) = await StartAsync();
        await using var _f = factory;
        await using var _m = mcp;
        var schemas = (await mcp.ListToolsAsync()).ToDictionary(tool => tool.Name, tool => tool.ProtocolTool.OutputSchema!.Value);
        // An open incident has no resolution time and its timeline has entries without text.
        var open = (await web.GetFromJsonAsync<JsonElement>("/api/incidents?status=Investigating&pageSize=1"))
            .GetProperty("items")[0];
        var incident = open.GetProperty("id").GetString();
        var service = open.GetProperty("serviceId").GetString();
        (string Tool, (string, object?)[] Arguments)[] calls =
        [
            ("search_incidents", [("status", "Investigating")]),
            ("get_incident", [("incidentId", incident)]),
            ("get_incident_timeline", [("incidentId", incident)]),
            ("find_related_incidents", [("incidentId", incident)]),
            ("list_services", []),
            ("get_service", [("serviceId", service)]),
        ];

        foreach (var (tool, arguments) in calls)
        {
            var result = Result(await CallAsync(mcp, tool, arguments));

            Assert.Empty(MissingRequired(schemas[tool], result, tool));
        }

        var summary = Result(await CallAsync(mcp, "search_incidents", ("status", "Investigating"))).GetProperty("items")[0];
        Assert.Equal(JsonValueKind.Null, summary.GetProperty("resolvedAt").ValueKind);
        var entries = Result(await CallAsync(mcp, "get_incident_timeline", ("incidentId", incident))).GetProperty("items");
        Assert.Contains(entries.EnumerateArray(), entry => entry.GetProperty("body").ValueKind == JsonValueKind.Null);
    }

    /// The properties a schema requires that a value lacks, by path. A client may
    /// check a result against the schema and refuse it, so a missing one is a defect.
    private static List<string> MissingRequired(JsonElement schema, JsonElement value, string path)
    {
        var missing = new List<string>();
        if (value.ValueKind == JsonValueKind.Array && schema.TryGetProperty("items", out var items))
        {
            foreach (var (item, index) in value.EnumerateArray().Select((item, index) => (item, index)))
            {
                missing.AddRange(MissingRequired(items, item, $"{path}[{index}]"));
            }
        }
        else if (value.ValueKind == JsonValueKind.Object)
        {
            if (schema.TryGetProperty("required", out var required))
            {
                missing.AddRange(required.EnumerateArray()
                    .Select(name => name.GetString()!)
                    .Where(name => !value.TryGetProperty(name, out _))
                    .Select(name => $"{path}.{name}"));
            }

            if (schema.TryGetProperty("properties", out var properties))
            {
                foreach (var property in properties.EnumerateObject())
                {
                    if (value.TryGetProperty(property.Name, out var child))
                    {
                        missing.AddRange(MissingRequired(property.Value, child, $"{path}.{property.Name}"));
                    }
                }
            }
        }

        return missing;
    }

    public static TheoryData<string, string, object, string> BadArguments => new()
    {
        { "search_incidents", "pageSize", 26, "pageSize" },
        { "search_incidents", "pageSize", 0, "pageSize" },
        { "search_incidents", "page", 0, "page" },
        { "search_incidents", "status", "Closed", "status" },
        { "search_incidents", "severity", "1", "severity" },
        { "search_incidents", "serviceId", "not-an-id", "serviceId" },
        { "search_incidents", "search", new string('a', 201), "search" },
        { "get_incident", "incidentId", "not-an-id", "incidentId" },
        { "get_incident_timeline", "incidentId", "", "incidentId" },
        { "list_services", "health", "Broken", "health" },
        { "get_service", "serviceId", "00000000-0000-0000-0000-000000000000", "serviceId" },
    };

    [Fact]
    public async Task A_missing_or_mistyped_argument_is_the_callers_to_correct_not_a_server_fault()
    {
        var logs = new CapturingLoggerProvider();
        var (factory, mcp, _) = await StartAsync(services => services.AddSingleton<ILoggerProvider>(logs));
        await using var _f = factory;
        await using var _m = mcp;

        var missing = Error(await CallAsync(mcp, "get_incident"));
        var mistyped = Error(await CallAsync(mcp, "search_incidents", ("page", "two")));

        Assert.Equal("validation_failed", missing.GetProperty("code").GetString());
        Assert.Equal("validation_failed", mistyped.GetProperty("code").GetString());
        Assert.Empty(logs.AtLeast(LogLevel.Error));
    }

    [Fact]
    public async Task Search_narrows_by_text_and_by_one_of_the_callers_own_services()
    {
        var (factory, mcp, web) = await StartAsync();
        await using var _f = factory;
        await using var _m = mcp;
        var byText = Result(await CallAsync(mcp, "search_incidents", ("search", "Card payments failing in the EU")));
        var found = byText.GetProperty("items")[0];
        var serviceId = found.GetProperty("serviceId").GetString()!;
        var expected = await web.GetFromJsonAsync<JsonElement>($"/api/incidents?serviceId={serviceId}&pageSize=25");

        var byService = Result(await CallAsync(mcp, "search_incidents", ("serviceId", serviceId), ("pageSize", 25)));

        Assert.Equal(1, byText.GetProperty("totalCount").GetInt32());
        Assert.Equal("Card payments failing in the EU", found.GetProperty("title").GetString());
        Assert.Equal(expected.GetProperty("totalCount").GetInt32(), byService.GetProperty("totalCount").GetInt32());
        Assert.All(
            byService.GetProperty("items").EnumerateArray(),
            item => Assert.Equal(serviceId, item.GetProperty("serviceId").GetString()));
    }

    [Theory]
    [MemberData(nameof(BadArguments))]
    public async Task An_argument_outside_the_contract_is_named_in_a_validation_error(
        string tool,
        string argument,
        object value,
        string field)
    {
        var (factory, mcp, _) = await StartAsync();
        await using var _f = factory;
        await using var _m = mcp;

        var error = Error(await CallAsync(mcp, tool, (argument, value)));

        Assert.Equal("validation_failed", error.GetProperty("code").GetString());
        Assert.True(
            error.GetProperty("errors").TryGetProperty(field, out _),
            $"The error should name '{field}': {error}");
        Assert.False(string.IsNullOrEmpty(error.GetProperty("traceId").GetString()));
    }

    [Fact]
    public async Task An_incident_comes_back_with_its_whole_description()
    {
        var token = NewToken();
        var foreignUser = Guid.NewGuid();
        await using var factory = new OpsBoardWebApplicationFactory(
            fixture.ConnectionString,
            settings: Settings(("reader", token, foreignUser)));
        await SeedAsync(factory);
        var foreign = await ArrangeForeignOrganizationAsync(factory, foreignUser, new string('d', 9_000));
        await using var mcp = await ConnectAsync(factory, token);

        var incident = Result(await CallAsync(mcp, "get_incident", ("incidentId", foreign.IncidentId.ToString())));

        Assert.Equal("Globex billing outage", incident.GetProperty("title").GetString());
        Assert.Equal("Globex Billing", incident.GetProperty("serviceName").GetString());
        Assert.Equal("High", incident.GetProperty("severity").GetString());
        Assert.Equal("Investigating", incident.GetProperty("status").GetString());
        Assert.Equal(new string('d', 9_000), incident.GetProperty("description").GetString());
    }

    [Fact]
    public async Task The_timeline_and_related_incidents_match_what_the_web_API_shows()
    {
        var (factory, mcp, web) = await StartAsync();
        await using var _f = factory;
        await using var _m = mcp;
        var found = await web.GetFromJsonAsync<JsonElement>(
            "/api/incidents?search=Card%20payments%20failing%20in%20the%20EU");
        var id = found.GetProperty("items")[0].GetProperty("id").GetString()!;
        var expectedTimeline = await web.GetFromJsonAsync<JsonElement>($"/api/incidents/{id}/timeline?pageSize=10");
        var expectedRelated = await web.GetFromJsonAsync<JsonElement>($"/api/incidents/{id}/related");

        var timeline = Result(await CallAsync(mcp, "get_incident_timeline", ("incidentId", id)));
        var related = Result(await CallAsync(mcp, "find_related_incidents", ("incidentId", id)));

        Assert.Equal(expectedTimeline.GetProperty("totalCount").GetInt32(), timeline.GetProperty("totalCount").GetInt32());
        Assert.Equal(
            expectedTimeline.GetProperty("items").EnumerateArray().Select(entry => entry.GetProperty("sequence").GetString()),
            timeline.GetProperty("items").EnumerateArray().Select(entry => entry.GetProperty("sequence").GetString()));
        // Each entry says what it was, so a join can be told from a leave, and the
        // page runs newest first, as the tool's description promises.
        Assert.Equal(
            expectedTimeline.GetProperty("items").EnumerateArray().Select(entry => entry.GetProperty("type").GetString()),
            timeline.GetProperty("items").EnumerateArray().Select(entry => entry.GetProperty("type").GetString()));
        var times = timeline.GetProperty("items").EnumerateArray()
            .Select(entry => entry.GetProperty("occurredAt").GetDateTimeOffset()).ToList();
        Assert.True(times.Count > 1, "The seeded incident should have several timeline entries.");
        Assert.Equal(times.OrderByDescending(time => time), times);
        Assert.Equal("IncidentCreated", timeline.GetProperty("items").EnumerateArray().Last().GetProperty("type").GetString());

        var first = related.GetProperty("items")[0];
        Assert.Equal(
            expectedRelated.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetString()),
            related.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetString()));
        Assert.Equal("Card authorizations timing out at the payment provider", first.GetProperty("title").GetString());
        Assert.True(first.GetProperty("sameService").GetBoolean());
        Assert.Equal(
            ["Card", "payments"],
            first.GetProperty("sharedWords").EnumerateArray().Select(word => word.GetString()));
    }

    [Fact]
    public async Task Services_are_listed_and_read_with_their_health()
    {
        var (factory, mcp, web) = await StartAsync();
        await using var _f = factory;
        await using var _m = mcp;
        var expected = await web.GetFromJsonAsync<JsonElement>("/api/services?pageSize=25");

        var page = Result(await CallAsync(mcp, "list_services"));
        var firstId = page.GetProperty("items")[0].GetProperty("id").GetString()!;
        var service = Result(await CallAsync(mcp, "get_service", ("serviceId", firstId)));

        Assert.Equal(expected.GetProperty("totalCount").GetInt32(), page.GetProperty("totalCount").GetInt32());
        Assert.Equal(
            expected.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("name").GetString()),
            page.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("name").GetString()));
        Assert.Equal(page.GetProperty("items")[0].GetProperty("name").GetString(), service.GetProperty("name").GetString());
        Assert.Contains(
            service.GetProperty("health").GetString(),
            new[] { "Operational", "Degraded", "Outage" });
    }

    [Fact]
    public async Task A_tool_that_overruns_its_time_is_stopped_and_says_so()
    {
        var token = NewToken();
        var settings = Settings(("reader", token, Viewer));
        settings["Mcp:ToolTimeoutSeconds"] = "1";
        await using var factory = new OpsBoardWebApplicationFactory(
            fixture.ConnectionString,
            configureServices: services =>
            {
                services.RemoveAll<IServiceData>();
                services.AddScoped<IServiceData, StalledServiceData>();
            },
            settings: settings);
        await SeedAsync(factory);
        await using var mcp = await ConnectAsync(factory, token);

        var error = Error(await CallAsync(mcp, "get_service", ("serviceId", Guid.NewGuid().ToString())));

        Assert.Equal("timeout", error.GetProperty("code").GetString());
    }

    [Fact]
    public async Task An_unexpected_failure_is_answered_without_detail_and_logged_once_as_an_error()
    {
        var logs = new CapturingLoggerProvider();
        var (factory, mcp, _) = await StartAsync(services =>
        {
            services.AddSingleton<ILoggerProvider>(logs);
            services.RemoveAll<IServiceData>();
            services.AddScoped<IServiceData, StalledServiceData>();
        });
        await using var _f = factory;
        await using var _m = mcp;

        var error = Error(await CallAsync(mcp, "list_services"));

        Assert.Equal("internal_error", error.GetProperty("code").GetString());
        Assert.Equal("The tool could not be completed.", error.GetProperty("message").GetString());
        var logged = Assert.Single(logs.AtLeast(LogLevel.Error));
        Assert.IsType<NotSupportedException>(logged.Exception);
        Assert.Contains(error.GetProperty("traceId").GetString()!, logged.Message);
    }

    [Fact]
    public async Task A_tool_never_runs_when_the_application_would_see_someone_else()
    {
        // Whatever names the current user, a call is served only when that user is
        // the one the client's token stands for.
        var (factory, mcp, _) = await StartAsync(services =>
        {
            services.RemoveAll<ICurrentUser>();
            services.AddScoped<ICurrentUser>(_ => new FixedUser(SeedIds.DemoUser));
        });
        await using var _f = factory;
        await using var _m = mcp;

        var refused = Error(await CallAsync(mcp, "search_incidents"));

        Assert.Equal("identity_unavailable", refused.GetProperty("code").GetString());
    }

    [Fact]
    public async Task It_serves_its_clients_when_the_demonstration_user_is_turned_off()
    {
        var token = NewToken();
        var settings = Settings(("reader", token, Viewer));
        settings["Demo:Enabled"] = "false";
        await using var factory = new OpsBoardWebApplicationFactory(fixture.ConnectionString, settings: settings);
        await SeedAsync(factory);
        await using var mcp = await ConnectAsync(factory, token);

        var page = Result(await CallAsync(mcp, "list_services", ("pageSize", 1)));

        Assert.True(page.GetProperty("totalCount").GetInt32() > 0);
    }

    private async Task<(OpsBoardWebApplicationFactory Factory, McpClient Mcp, HttpClient Web)> StartAsync(
        Action<IServiceCollection>? configureServices = null)
    {
        var token = NewToken();
        // The web client is the same Viewer, so both sides answer for one caller.
        var factory = new OpsBoardWebApplicationFactory(
            fixture.ConnectionString,
            Viewer,
            configureServices,
            settings: Settings(("reader", token, Viewer)));
        await SeedAsync(factory);
        return (factory, await ConnectAsync(factory, token), factory.CreateClient());
    }

    private sealed class FixedUser(Guid userId) : ICurrentUser
    {
        public Task<CurrentUser> GetAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new CurrentUser(userId, SeedIds.Acme, Domain.Enums.UserRole.Administrator));
    }

    /// A data source that never answers a read, so only the tool's own limit can
    /// end that call, and that fails outright on everything else.
    private sealed class StalledServiceData : IServiceData
    {
        public async Task<ServiceDto?> GetAsync(Guid organizationId, Guid id, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return null;
        }

        public Task<(IReadOnlyList<ServiceDto> Items, int TotalCount)> ListAsync(
            Guid organizationId,
            ServiceQuery query,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<Service?> GetForUpdateAsync(Guid organizationId, Guid id, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> TeamExistsAsync(Guid organizationId, Guid teamId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> ServiceExistsAsync(Guid organizationId, Guid serviceId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ServiceDto> CreateAsync(Service service, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ServiceDto> UpdateAsync(Service service, long expectedVersion, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
