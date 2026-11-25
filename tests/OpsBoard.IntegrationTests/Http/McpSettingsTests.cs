using Microsoft.Extensions.Configuration;
using OpsBoard.Api.Mcp;
using Xunit;

namespace OpsBoard.IntegrationTests.Http;

/// The MCP endpoint is configured wrongly or not at all: a mistake stops the
/// start with the setting's name, instead of opening an endpoint nobody meant.
[Trait("Category", "Configuration")]
public sealed class McpSettingsTests
{
    // Hashes of plain words, computed here so the source holds nothing token-shaped.
    private static readonly string Hash = McpTestClient.Sha256("first");
    private static readonly string OtherHash = McpTestClient.Sha256("second");
    private const string User = "10000000-0000-4000-8000-000000030001";

    [Fact]
    public void It_is_off_when_nothing_is_configured()
    {
        var settings = McpSettings.From(Configuration([]));
        var turnedOff = McpSettings.From(Configuration(new() { ["Mcp:Enabled"] = "false" }));

        Assert.False(turnedOff.Enabled);
        Assert.False(settings.Enabled);
        Assert.Empty(settings.Clients);
    }

    [Fact]
    public void A_client_is_read_with_the_defaults_for_time_and_allowance()
    {
        var settings = McpSettings.From(Configuration(Client(0, "reader", Hash, User)));

        var client = Assert.Single(settings.Clients);
        Assert.True(settings.Enabled);
        Assert.Equal("reader", client.Name);
        Assert.Equal(Guid.Parse(User), client.UserId);
        Assert.Equal(Convert.FromHexString(Hash), client.TokenHash);
        Assert.Equal(TimeSpan.FromSeconds(10), settings.ToolTimeout);
        Assert.Equal(60, settings.RequestsPerMinute);
        Assert.Equal(30, settings.RefusalsPerMinute);
    }

    public static TheoryData<string, string?, string> Mistakes => new()
    {
        { "Mcp:Enabled", "yes", "Mcp:Enabled" },
        { "Mcp:Clients:0:Name", null, "Mcp:Clients:0:Name" },
        { "Mcp:Clients:0:Name", "Has Spaces", "Mcp:Clients:0:Name" },
        { "Mcp:Clients:0:TokenSha256", "abc123", "Mcp:Clients:0:TokenSha256" },
        { "Mcp:Clients:0:TokenSha256", null, "Mcp:Clients:0:TokenSha256" },
        { "Mcp:Clients:0:TokenSha256", McpTestClient.Sha256("first") + "\n", "Mcp:Clients:0:TokenSha256" },
        { "Mcp:Clients:0:Name", "reader\n", "Mcp:Clients:0:Name" },
        { "Mcp:Clients:0:UserId", "someone", "Mcp:Clients:0:UserId" },
        { "Mcp:Clients:0:UserId", "00000000-0000-0000-0000-000000000000", "Mcp:Clients:0:UserId" },
        { "Mcp:ToolTimeoutSeconds", "0", "Mcp:ToolTimeoutSeconds" },
        { "Mcp:ToolTimeoutSeconds", "600", "Mcp:ToolTimeoutSeconds" },
        { "Mcp:RequestsPerMinute", "many", "Mcp:RequestsPerMinute" },
        { "Mcp:RefusalsPerMinute", "0", "Mcp:RefusalsPerMinute" },
    };

    [Theory]
    [MemberData(nameof(Mistakes))]
    public void A_mistaken_setting_stops_the_start_and_is_named(string key, string? value, string named)
    {
        var values = Client(0, "reader", Hash, User);
        values[key] = value;

        var failure = Assert.Throws<InvalidOperationException>(() => McpSettings.From(Configuration(values)));

        Assert.Contains(named, failure.Message);
    }

    [Fact]
    public void Turning_it_on_without_a_client_stops_the_start()
    {
        var failure = Assert.Throws<InvalidOperationException>(
            () => McpSettings.From(Configuration(new() { ["Mcp:Enabled"] = "true" })));

        Assert.Contains("Mcp:Clients", failure.Message);
    }

    [Fact]
    public void Two_clients_may_not_share_a_name_or_a_token()
    {
        var sameName = Client(0, "reader", Hash, User);
        foreach (var (key, value) in Client(1, "reader", OtherHash, User))
        {
            sameName[key] = value;
        }

        var sameToken = Client(0, "reader", Hash, User);
        foreach (var (key, value) in Client(1, "writer", Hash.ToLowerInvariant(), User))
        {
            sameToken[key] = value;
        }

        var nameFailure = Assert.Throws<InvalidOperationException>(() => McpSettings.From(Configuration(sameName)));
        var tokenFailure = Assert.Throws<InvalidOperationException>(() => McpSettings.From(Configuration(sameToken)));

        Assert.Contains("Mcp:Clients:1:Name", nameFailure.Message);
        Assert.Contains("Mcp:Clients:1:TokenSha256", tokenFailure.Message);
    }

    [Fact]
    public void A_failure_never_repeats_the_configured_hash()
    {
        var values = Client(0, "reader", Hash[..^2], User);

        var failure = Assert.Throws<InvalidOperationException>(() => McpSettings.From(Configuration(values)));

        Assert.DoesNotContain(Hash[..^2], failure.Message);
    }

    private static Dictionary<string, string?> Client(int index, string name, string hash, string userId) => new()
    {
        ["Mcp:Enabled"] = "true",
        [$"Mcp:Clients:{index}:Name"] = name,
        [$"Mcp:Clients:{index}:TokenSha256"] = hash,
        [$"Mcp:Clients:{index}:UserId"] = userId,
    };

    private static IConfiguration Configuration(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();
}
