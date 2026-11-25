using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using OpsBoard.Infrastructure.Persistence;
using OpsBoard.Infrastructure.Persistence.Seed;
using OpsBoard.IntegrationTests.Fixtures;
using Xunit;
using static OpsBoard.IntegrationTests.Http.McpTestClient;

namespace OpsBoard.IntegrationTests.Http;

/// Where the MCP endpoint ends and the web API begins, asked in every spelling a
/// path allows. Requests go over a socket to the real web server: an HTTP client
/// tidies a path before sending it and the in-memory server never reads a
/// request line, so neither shows what a path written to mislead does.
[Collection("Postgres")]
[Trait("Category", "Http")]
public sealed class McpBoundaryTests(PostgresFixture fixture)
{
    private const string Initialize =
        """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"boundary-test","version":"1"}}}""";

    /// Each of these is the endpoint once the web server has read it.
    public static TheoryData<string> SpellingsOfTheEndpoint => new()
    {
        "/mcp",
        "/mcp/",
        "/MCP",
        "/%6Dcp",
        "/./mcp",
        "/mcp/x/..",
        "/api/../mcp",
        "/mcp?next=/api/current-user",
        // What a proxy that decodes %2F picks as /api/ and a web server reads as /mcp/.
        "/mcp/..%2Fapi%2Fx/../",
    };

    [Theory]
    [MemberData(nameof(SpellingsOfTheEndpoint))]
    public async Task The_endpoint_needs_a_token_however_its_path_is_written(string target)
    {
        var token = NewToken();
        await using var server = await StartAsync(Settings(("reader", token, SeedIds.DemoUser)));

        var withNothing = await server.SendAsync("POST", target, authorization: null, Initialize);
        var withAnotherToken = await server.SendAsync("POST", target, $"Bearer {NewToken()}", Initialize);
        var withTheToken = await server.SendAsync("POST", target, $"Bearer {token}", Initialize);

        Assert.Equal(401, withNothing.Status);
        Assert.Equal(401, withAnotherToken.Status);
        Assert.Equal(200, withTheToken.Status);
    }

    /// Each of these looks like the endpoint and is not it.
    public static TheoryData<string> PathsBesideTheEndpoint => new()
    {
        "/mcpx",
        "/mcp/x",
        "/mcp%2F",
        "/mcp;x",
        "//mcp",
        "/api/mcp",
        "/mcp/..%2Fapi%2Fx",
        "/api/..%5C..%5Cmcp",
    };

    [Theory]
    [MemberData(nameof(PathsBesideTheEndpoint))]
    public async Task A_path_beside_the_endpoint_serves_nothing_even_to_a_client(string target)
    {
        var token = NewToken();
        await using var server = await StartAsync(Settings(("reader", token, SeedIds.DemoUser)));

        var answer = await server.SendAsync("POST", target, $"Bearer {token}", Initialize);

        Assert.Equal(404, answer.Status);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    [InlineData("HEAD")]
    public async Task The_endpoint_takes_only_the_method_the_transport_uses(string method)
    {
        var token = NewToken();
        await using var server = await StartAsync(Settings(("reader", token, SeedIds.DemoUser)));

        var answer = await server.SendAsync(method, "/mcp", $"Bearer {token}", method == "HEAD" ? null : Initialize);

        Assert.Equal(405, answer.Status);
    }

    /// Each of these is the same web API route once the web server has read it.
    public static TheoryData<string> SpellingsOfAWebApiRoute => new()
    {
        "/api/current-user",
        "/api/current-user/",
        "/API/Current-User",
        "/%61pi/current-user",
        "/api/./current-user",
        "/mcp/../api/current-user",
    };

    [Theory]
    [MemberData(nameof(SpellingsOfAWebApiRoute))]
    public async Task A_token_changes_nothing_on_the_web_API_however_the_path_is_written(string target)
    {
        var token = NewToken();
        var foreignUser = Guid.NewGuid();
        await using var server = await StartAsync(Settings(("globex-agent", token, foreignUser)));
        await SeedAsync(server.Factory);
        await ArrangeForeignOrganizationAsync(server.Factory, foreignUser);

        var plain = await server.SendAsync("GET", target, authorization: null);
        var withTheToken = await server.SendAsync("GET", target, $"Bearer {token}");

        Assert.Equal(200, plain.Status);
        Assert.Contains(SeedIds.DemoUser.ToString(), plain.Body);
        Assert.Equal(200, withTheToken.Status);
        Assert.Equal(plain.Body, withTheToken.Body);
    }

    [Fact]
    public async Task With_no_demonstration_user_a_token_still_opens_no_web_API_route_to_read_or_to_write()
    {
        var token = NewToken();
        var settings = Settings(("reader", token, SeedIds.D(3, 2)));
        settings["Demo:Enabled"] = "false";
        await using var server = await StartAsync(settings);
        await SeedAsync(server.Factory);
        var service = SeedIds.D(4, 1);
        var incident = $$"""{"title":"Raised with an MCP token","description":"Must never be stored.","severity":"Low","serviceId":"{{service}}"}""";
        var before = await CountIncidentsAsync(server.Factory);

        var read = await server.SendAsync("GET", "/api/incidents", $"Bearer {token}");
        var written = await server.SendAsync("POST", "/api/incidents", $"Bearer {token}", incident);
        var writtenPlain = await server.SendAsync("POST", "/api/incidents", authorization: null, incident);

        // The client's user is an administrator, so only the missing identity stops these.
        Assert.Equal(401, read.Status);
        Assert.Equal(401, written.Status);
        Assert.Equal(writtenPlain.Status, written.Status);
        Assert.Contains("identity_unavailable", written.Body);
        Assert.Equal(before, await CountIncidentsAsync(server.Factory));
    }

    [Fact]
    public async Task The_token_scheme_is_never_the_default_and_declines_any_path_but_its_own()
    {
        var token = NewToken();
        await using var factory = new OpsBoardWebApplicationFactory(
            fixture.ConnectionString,
            settings: Settings(("reader", token, SeedIds.DemoUser)));
        var schemes = factory.Services.GetRequiredService<IAuthenticationSchemeProvider>();

        // Two separate rules. The first: no scheme runs unless a policy names it.
        Assert.Null(await schemes.GetDefaultAuthenticateSchemeAsync());
        Assert.Null(await schemes.GetDefaultChallengeSchemeAsync());
        // The second, with the first set aside by naming the scheme outright: it
        // still reads a token on its own path only.
        Assert.False((await AuthenticateAsync(factory.Services, "/api/incidents", token)).Succeeded);
        Assert.False((await AuthenticateAsync(factory.Services, "/mcpx", token)).Succeeded);
        Assert.True((await AuthenticateAsync(factory.Services, "/mcp", token)).Succeeded);
    }

    [Fact]
    public async Task A_body_sent_without_its_length_is_cut_off_at_the_limit()
    {
        var token = NewToken();
        await using var server = await StartAsync(Settings(("reader", token, SeedIds.DemoUser)));
        var oversized = Initialize.Replace("boundary-test", new string('x', 100_000));

        var answer = await server.SendAsync("POST", "/mcp", $"Bearer {token}", oversized, chunked: true);

        Assert.Equal(413, answer.Status);
    }

    /// Runs the token scheme by name, as a policy that named it would, on a request of its own.
    private static async Task<AuthenticateResult> AuthenticateAsync(IServiceProvider services, string path, string token)
    {
        await using var scope = services.CreateAsyncScope();
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        http.Request.Path = path;
        http.Request.Headers.Authorization = $"Bearer {token}";
        return await http.AuthenticateAsync("McpClient");
    }

    private static async Task<int> CountIncidentsAsync(OpsBoardWebApplicationFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpsBoardDbContext>();
        return db.Incidents.Count();
    }

    private async Task<RunningServer> StartAsync(Dictionary<string, string?> settings)
    {
        var factory = new OpsBoardWebApplicationFactory(fixture.ConnectionString, settings: settings);
        factory.UseKestrel(0);
        factory.StartServer();
        var address = factory.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new RunningServer(factory, new Uri(address));
    }

    private sealed record Answer(int Status, string Body);

    private sealed class RunningServer(OpsBoardWebApplicationFactory factory, Uri address) : IAsyncDisposable
    {
        public OpsBoardWebApplicationFactory Factory => factory;

        /// Writes the request line as given, so the path arrives as it is spelled here.
        public async Task<Answer> SendAsync(
            string method,
            string target,
            string? authorization,
            string? body = null,
            bool chunked = false)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(address.Host, address.Port, timeout.Token);
            await using var stream = tcp.GetStream();

            var request = new StringBuilder()
                .Append($"{method} {target} HTTP/1.1\r\n")
                .Append($"Host: {address.Authority}\r\n")
                .Append("Connection: close\r\n")
                .Append("Accept: application/json, text/event-stream\r\n");
            if (authorization is not null)
            {
                request.Append($"Authorization: {authorization}\r\n");
            }

            if (body is not null)
            {
                request.Append("Content-Type: application/json\r\n");
                request.Append(chunked
                    ? "Transfer-Encoding: chunked\r\n\r\n" + Chunked(body)
                    : $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n{body}");
            }
            else
            {
                request.Append("\r\n");
            }

            var text = await ExchangeAsync(stream, Encoding.UTF8.GetBytes(request.ToString()), timeout.Token);
            var status = int.Parse(text.Split(' ', 3)[1]);
            var split = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            return new Answer(status, split < 0 ? string.Empty : text[(split + 4)..]);
        }

        public ValueTask DisposeAsync() => factory.DisposeAsync();

        /// Writes and reads at once. A server that refuses a request partway
        /// through may close while the rest is still being sent, so a broken
        /// write or read ends the exchange with whatever answer had arrived.
        private static async Task<string> ExchangeAsync(NetworkStream stream, byte[] request, CancellationToken cancellationToken)
        {
            var write = stream.WriteAsync(request, cancellationToken).AsTask();
            using var answer = new MemoryStream();
            var buffer = new byte[8_192];
            try
            {
                int read;
                while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    answer.Write(buffer, 0, read);
                }
            }
            catch (IOException)
            {
                // The server closed first; what arrived before that is the answer.
            }

            try
            {
                await write;
            }
            catch (IOException)
            {
                // The rest of the request was no longer wanted.
            }

            return Encoding.UTF8.GetString(answer.ToArray());
        }

        private static string Chunked(string body)
        {
            const int size = 8_192;
            var chunks = new StringBuilder();
            for (var at = 0; at < body.Length; at += size)
            {
                var chunk = body.Substring(at, Math.Min(size, body.Length - at));
                chunks.Append($"{chunk.Length:x}\r\n{chunk}\r\n");
            }

            return chunks.Append("0\r\n\r\n").ToString();
        }
    }
}
