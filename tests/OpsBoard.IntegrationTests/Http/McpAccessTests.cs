using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using OpsBoard.Infrastructure.Persistence.Seed;
using OpsBoard.IntegrationTests.Fixtures;
using Xunit;
using static OpsBoard.IntegrationTests.Http.McpTestClient;

namespace OpsBoard.IntegrationTests.Http;

/// Who may reach the MCP endpoint and what they may see through it. A client is
/// a token, and a token is one OpsBoard user: it reads that user's organization
/// and nothing else, and it never becomes the demonstration user.
[Collection("Postgres")]
[Trait("Category", "Http")]
public sealed class McpAccessTests(PostgresFixture fixture)
{
    private const string Initialize =
        """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"access-test","version":"1"}}}""";

    [Fact]
    public async Task The_endpoint_does_not_exist_until_it_is_turned_on()
    {
        await using var factory = new OpsBoardWebApplicationFactory(fixture.ConnectionString);

        var response = await factory.CreateClient().SendAsync(Post($"Bearer {NewToken()}"));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    public static TheoryData<string?> RefusedCredentials => new()
    {
        { null },
        { "Bearer" },
        { $"Bearer {new string('b', 64)}" },
        { "Basic b3BzOmJvYXJk" },
        { $"Bearer {new string('a', 600)}" },
    };

    [Theory]
    [MemberData(nameof(RefusedCredentials))]
    public async Task A_request_without_a_configured_token_is_refused(string? authorization)
    {
        await using var factory = new OpsBoardWebApplicationFactory(
            fixture.ConnectionString,
            settings: Settings(("reader", NewToken(), SeedIds.DemoUser)));

        var response = await factory.CreateClient().SendAsync(Post(authorization));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("Bearer", response.Headers.WwwAuthenticate.ToString());
    }

    [Fact]
    public async Task A_configured_token_is_let_in()
    {
        var token = NewToken();
        await using var factory = new OpsBoardWebApplicationFactory(
            fixture.ConnectionString,
            settings: Settings(("reader", token, SeedIds.DemoUser)));

        var response = await factory.CreateClient().SendAsync(Post($"Bearer {token}"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task A_client_reads_its_own_organization_and_never_the_demonstration_users()
    {
        var token = NewToken();
        var foreignUser = Guid.NewGuid();
        await using var factory = new OpsBoardWebApplicationFactory(
            fixture.ConnectionString,
            settings: Settings(("globex-agent", token, foreignUser)));
        await SeedAsync(factory);
        var foreign = await ArrangeForeignOrganizationAsync(factory, foreignUser);
        var web = factory.CreateClient();
        var acmeIncident = await FirstIdAsync(web, "/api/incidents?pageSize=1");
        var acmeService = await FirstIdAsync(web, "/api/services?pageSize=1");
        await using var mcp = await ConnectAsync(factory, token);

        var page = Result(await CallAsync(mcp, "search_incidents", ("pageSize", 25)));
        var services = Result(await CallAsync(mcp, "list_services"));

        Assert.Equal(1, page.GetProperty("totalCount").GetInt32());
        Assert.Equal(foreign.IncidentId.ToString(), page.GetProperty("items")[0].GetProperty("id").GetString());
        Assert.Equal(foreign.ServiceId.ToString(), Assert.Single(services.GetProperty("items").EnumerateArray()).GetProperty("id").GetString());

        // Another organization's record answers exactly as a record that does not
        // exist, so a client cannot learn which ids are in use elsewhere.
        var missing = Error(await CallAsync(mcp, "get_incident", ("incidentId", Guid.NewGuid().ToString())));
        Assert.Equal("unavailable", missing.GetProperty("code").GetString());
        foreach (var tool in new[] { "get_incident", "get_incident_timeline", "find_related_incidents" })
        {
            var refused = Error(await CallAsync(mcp, tool, ("incidentId", acmeIncident)));
            Assert.Equal("unavailable", refused.GetProperty("code").GetString());
            Assert.Equal(missing.GetProperty("message").GetString(), refused.GetProperty("message").GetString());
        }

        var refusedService = Error(await CallAsync(mcp, "get_service", ("serviceId", acmeService)));
        Assert.Equal("unavailable", refusedService.GetProperty("code").GetString());
        var refusedFilter = Error(await CallAsync(mcp, "search_incidents", ("serviceId", acmeService)));
        Assert.Equal("unavailable", refusedFilter.GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_token_does_not_change_who_the_web_API_serves()
    {
        var token = NewToken();
        var foreignUser = Guid.NewGuid();
        await using var factory = new OpsBoardWebApplicationFactory(
            fixture.ConnectionString,
            settings: Settings(("globex-agent", token, foreignUser)));
        await SeedAsync(factory);
        await ArrangeForeignOrganizationAsync(factory, foreignUser);
        var web = factory.CreateClient();

        var plain = await web.GetStringAsync("/api/current-user");
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/current-user");
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
        var withToken = await (await web.SendAsync(request)).Content.ReadAsStringAsync();

        Assert.Contains(SeedIds.DemoUser.ToString(), plain);
        Assert.Equal(plain, withToken);
    }

    [Fact]
    public async Task A_client_whose_user_is_gone_is_refused_and_given_no_data()
    {
        var token = NewToken();
        await using var factory = new OpsBoardWebApplicationFactory(
            fixture.ConnectionString,
            settings: Settings(("orphan", token, Guid.NewGuid())));
        await SeedAsync(factory);
        await using var mcp = await ConnectAsync(factory, token);

        var refused = Error(await CallAsync(mcp, "search_incidents"));

        Assert.Equal("identity_unavailable", refused.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Each_client_has_its_own_request_allowance()
    {
        var busy = NewToken();
        var quiet = NewToken();
        var settings = Settings(("busy", busy, SeedIds.DemoUser), ("quiet", quiet, SeedIds.DemoUser));
        settings["Mcp:RequestsPerMinute"] = "2";
        await using var factory = new OpsBoardWebApplicationFactory(fixture.ConnectionString, settings: settings);
        var web = factory.CreateClient();

        var first = await web.SendAsync(Post($"Bearer {busy}"));
        var second = await web.SendAsync(Post($"Bearer {busy}"));
        var third = await web.SendAsync(Post($"Bearer {busy}"));
        var other = await web.SendAsync(Post($"Bearer {quiet}"));

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, third.StatusCode);
        Assert.True(third.Headers.RetryAfter?.Delta > TimeSpan.Zero, "A refused client is told when to try again.");
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
    }

    [Fact]
    public async Task Requests_without_a_valid_token_share_one_allowance_that_a_client_never_spends()
    {
        var token = NewToken();
        var unknown = NewToken();
        var clock = new ManualClock();
        var logs = new CapturingLoggerProvider();
        var settings = Settings(("reader", token, SeedIds.DemoUser));
        settings["Mcp:RefusalsPerMinute"] = "2";
        await using var factory = new OpsBoardWebApplicationFactory(
            fixture.ConnectionString,
            configureServices: services =>
            {
                services.AddSingleton<ILoggerProvider>(logs);
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
            },
            settings: settings);
        var web = factory.CreateClient();

        var first = await web.SendAsync(Post($"Bearer {unknown}"));
        var second = await web.SendAsync(Post(authorization: null));
        var third = await web.SendAsync(Post($"Bearer {unknown}"));
        var fourth = await web.SendAsync(Post(authorization: null));
        var client = await web.SendAsync(Post($"Bearer {token}"));
        clock.Advance(TimeSpan.FromSeconds(61));
        var afterTheMinute = await web.SendAsync(Post($"Bearer {unknown}"));

        Assert.Equal(HttpStatusCode.Unauthorized, first.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, second.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, third.StatusCode);
        Assert.True(third.Headers.RetryAfter?.Delta > TimeSpan.Zero, "A refused caller is told when the minute ends.");
        // An unknown token and no token are answered alike, so neither answer says which tokens exist.
        Assert.Equal(HttpStatusCode.TooManyRequests, fourth.StatusCode);
        Assert.Equal(third.Headers.RetryAfter?.Delta, fourth.Headers.RetryAfter?.Delta);
        // A real client is let in while the refusals are used up, and they come back with the next minute.
        Assert.Equal(HttpStatusCode.OK, client.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, afterTheMinute.StatusCode);
        // Said once for the minute, not once per request, and never with a token.
        Assert.Single(logs.AtLeast(LogLevel.Warning), entry => entry.Message.Contains("without a valid MCP token"));
        Assert.DoesNotContain(logs.Entries, entry => entry.Message.Contains(unknown) || entry.Message.Contains(token));
    }

    [Fact]
    public async Task A_request_larger_than_any_tool_call_is_refused_unread()
    {
        var token = NewToken();
        await using var factory = new OpsBoardWebApplicationFactory(
            fixture.ConnectionString,
            settings: Settings(("reader", token, SeedIds.DemoUser)));
        var oversized = Initialize.Replace("access-test", new string('x', 100_000));

        var response = await factory.CreateClient().SendAsync(Post($"Bearer {token}", oversized));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task Every_call_is_logged_with_its_client_and_outcome_and_never_its_token()
    {
        var token = NewToken();
        var logs = new CapturingLoggerProvider();
        await using var factory = new OpsBoardWebApplicationFactory(
            fixture.ConnectionString,
            configureServices: services => services.AddSingleton<ILoggerProvider>(logs),
            settings: Settings(("audited-client", token, SeedIds.DemoUser)));
        await SeedAsync(factory);
        await using var mcp = await ConnectAsync(factory, token);

        Result(await CallAsync(mcp, "search_incidents", ("pageSize", 1)));
        Error(await CallAsync(mcp, "get_incident", ("incidentId", Guid.NewGuid().ToString())));

        var calls = logs.Entries.Where(entry => entry.Category == "OpsBoard.Mcp").Select(entry => entry.Message).ToList();
        Assert.Contains(calls, m => m.Contains("search_incidents") && m.Contains("audited-client") && m.Contains(" ok "));
        Assert.Contains(calls, m => m.Contains("get_incident") && m.Contains("audited-client") && m.Contains(" unavailable "));
        Assert.DoesNotContain(logs.Entries, entry => entry.Message.Contains(token) || entry.Message.Contains(Sha256(token)));
        Assert.Empty(logs.AtLeast(LogLevel.Error));
    }

    [Fact]
    public async Task A_call_for_a_tool_that_does_not_exist_is_not_logged_as_answered()
    {
        var token = NewToken();
        var logs = new CapturingLoggerProvider();
        await using var factory = new OpsBoardWebApplicationFactory(
            fixture.ConnectionString,
            configureServices: services => services.AddSingleton<ILoggerProvider>(logs),
            settings: Settings(("audited-client", token, SeedIds.DemoUser)));
        await SeedAsync(factory);
        await using var mcp = await ConnectAsync(factory, token);

        await Assert.ThrowsAnyAsync<Exception>(async () => await CallAsync(mcp, "delete_incident"));

        var calls = logs.Entries.Where(entry => entry.Category == "OpsBoard.Mcp").Select(entry => entry.Message).ToList();
        Assert.Contains(calls, m => m.Contains("delete_incident") && m.Contains(" protocol_error "));
        Assert.DoesNotContain(calls, m => m.Contains(" ok "));
    }

    private static HttpRequestMessage Post(string? authorization, string body = Initialize)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (authorization is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        }

        return request;
    }

    /// Elapsed time that moves only when told to; the time of day is left alone.
    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    private static async Task<string> FirstIdAsync(HttpClient web, string path)
    {
        var page = await web.GetFromJsonAsync<JsonElement>(path);
        return page.GetProperty("items")[0].GetProperty("id").GetString()!;
    }
}
