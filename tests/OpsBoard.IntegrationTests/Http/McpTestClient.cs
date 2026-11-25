using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using OpsBoard.Domain.Entities;
using OpsBoard.Domain.Enums;
using OpsBoard.Infrastructure.Persistence;
using OpsBoard.Infrastructure.Persistence.Seed;

namespace OpsBoard.IntegrationTests.Http;

/// What the MCP tests share: tokens made for the run, the settings that turn the
/// endpoint on for them, and a client from the official SDK talking to the API
/// in memory.
internal static class McpTestClient
{
    /// A token is made per test, so no token-shaped text is kept in the source.
    public static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    public static Dictionary<string, string?> Settings(
        params (string Name, string Token, Guid UserId)[] clients)
    {
        var settings = new Dictionary<string, string?> { ["Mcp:Enabled"] = "true" };
        for (var i = 0; i < clients.Length; i++)
        {
            var index = i.ToString(CultureInfo.InvariantCulture);
            settings[$"Mcp:Clients:{index}:Name"] = clients[i].Name;
            settings[$"Mcp:Clients:{index}:TokenSha256"] = Sha256(clients[i].Token);
            settings[$"Mcp:Clients:{index}:UserId"] = clients[i].UserId.ToString();
        }

        return settings;
    }

    public static string Sha256(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public static async Task<McpClient> ConnectAsync(OpsBoardWebApplicationFactory factory, string token)
    {
        var http = factory.CreateClient();
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri(http.BaseAddress!, "/mcp"),
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {token}" },
            },
            http,
            loggerFactory: null,
            ownsHttpClient: true);
        return await McpClient.CreateAsync(transport);
    }

    public static async Task<CallToolResult> CallAsync(
        McpClient client,
        string tool,
        params (string Name, object? Value)[] arguments) =>
        await client.CallToolAsync(tool, arguments.ToDictionary(a => a.Name, a => a.Value));

    /// The typed result of a call that succeeded.
    public static JsonElement Result(CallToolResult result)
    {
        Assert.True(result.IsError is not true, $"Expected a result but the tool answered an error: {Text(result)}");
        Assert.NotNull(result.StructuredContent);
        return JsonSerializer.SerializeToElement(result.StructuredContent);
    }

    /// The error of a call the server refused: code, message and trace.
    public static JsonElement Error(CallToolResult result)
    {
        Assert.True(result.IsError is true, $"Expected an error but the tool answered: {Text(result)}");
        return JsonDocument.Parse(Text(result)).RootElement.GetProperty("error");
    }

    public static async Task SeedAsync(OpsBoardWebApplicationFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<DemoSeedRunner>().RunAsync(CancellationToken.None);
    }

    /// A second organization with one user, one service and one incident. The
    /// user's id is chosen by the caller, since a client must name it in settings
    /// before the application starts.
    public static async Task<ForeignOrganization> ArrangeForeignOrganizationAsync(
        OpsBoardWebApplicationFactory factory,
        Guid userId,
        string incidentDescription = "Belongs to another organization.",
        string incidentTitle = "Globex billing outage")
    {
        var organizationId = Guid.NewGuid();
        var teamId = Guid.NewGuid();
        var serviceId = Guid.NewGuid();
        var incidentId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpsBoardDbContext>();
        db.AddRange(
            Organization.Create(organizationId, $"Globex {organizationId:N}"),
            Team.Create(teamId, organizationId, "Globex Platform"),
            User.Create(userId, organizationId, teamId, "Globex Viewer", UserRole.Viewer),
            Service.Create(serviceId, organizationId, teamId, "Globex Billing", "Foreign service", now),
            Incident.Create(
                incidentId,
                organizationId,
                serviceId,
                userId,
                incidentTitle,
                incidentDescription,
                IncidentSeverity.High,
                now));
        await db.SaveChangesAsync();

        return new ForeignOrganization(organizationId, userId, serviceId, incidentId);
    }

    private static string Text(CallToolResult result) =>
        string.Join("\n", result.Content.OfType<TextContentBlock>().Select(block => block.Text));
}

internal sealed record ForeignOrganization(Guid OrganizationId, Guid UserId, Guid ServiceId, Guid IncidentId);
