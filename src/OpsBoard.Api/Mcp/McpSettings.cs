using System.Globalization;
using System.Text.RegularExpressions;

namespace OpsBoard.Api.Mcp;

/// One MCP client: the name its calls are logged under, the SHA-256 of its
/// token, and the OpsBoard user it reads as. The token itself is never stored.
public sealed record McpClientSettings(string Name, byte[] TokenHash, Guid UserId);

/// The `Mcp` configuration section. The endpoint is off unless `Mcp:Enabled` is
/// true, and a mistake in the section stops the start, naming the setting,
/// instead of opening an endpoint that nobody meant to open.
public sealed partial record McpSettings(
    bool Enabled,
    IReadOnlyList<McpClientSettings> Clients,
    TimeSpan ToolTimeout,
    int RequestsPerMinute,
    int RefusalsPerMinute)
{
    private const string Section = "Mcp";

    public static McpSettings Off { get; } = new(false, [], TimeSpan.FromSeconds(10), 60, 30);

    public static McpSettings From(IConfiguration configuration)
    {
        var section = configuration.GetSection(Section);
        var enabledText = section["Enabled"];
        if (enabledText is null)
        {
            return Off;
        }

        if (!bool.TryParse(enabledText, out var enabled))
        {
            throw Mistake("Mcp:Enabled", "must be true or false");
        }

        if (!enabled)
        {
            return Off;
        }

        var timeout = Number(section, "ToolTimeoutSeconds", fallback: 10, min: 1, max: 60);
        var perMinute = Number(section, "RequestsPerMinute", fallback: 60, min: 1, max: 600);
        var refusals = Number(section, "RefusalsPerMinute", fallback: 30, min: 1, max: 600);
        var clients = new List<McpClientSettings>();
        foreach (var child in section.GetSection("Clients").GetChildren())
        {
            clients.Add(Client(child, clients));
        }

        if (clients.Count == 0)
        {
            throw Mistake("Mcp:Clients", "needs at least one client when Mcp:Enabled is true");
        }

        return new McpSettings(true, clients, TimeSpan.FromSeconds(timeout), perMinute, refusals);
    }

    private static McpClientSettings Client(IConfigurationSection child, List<McpClientSettings> earlier)
    {
        var name = child["Name"];
        if (name is null || !ClientName().IsMatch(name))
        {
            throw Mistake($"{child.Path}:Name", "must be 1 to 63 lowercase letters, digits or hyphens");
        }

        if (earlier.Any(client => client.Name == name))
        {
            throw Mistake($"{child.Path}:Name", "repeats an earlier client's name");
        }

        // The value is never echoed: a hash that was mistyped may still be a real one.
        var hashText = child["TokenSha256"];
        if (hashText is null || !Sha256Hex().IsMatch(hashText))
        {
            throw Mistake($"{child.Path}:TokenSha256", "must be the token's SHA-256 as 64 hexadecimal characters");
        }

        var hash = Convert.FromHexString(hashText);
        if (earlier.Any(client => client.TokenHash.AsSpan().SequenceEqual(hash)))
        {
            throw Mistake($"{child.Path}:TokenSha256", "repeats an earlier client's token");
        }

        if (!Guid.TryParse(child["UserId"], out var userId) || userId == Guid.Empty)
        {
            throw Mistake($"{child.Path}:UserId", "must be the id of the user the client reads as");
        }

        return new McpClientSettings(name, hash, userId);
    }

    private static int Number(IConfigurationSection section, string key, int fallback, int min, int max)
    {
        var text = section[key];
        if (text is null)
        {
            return fallback;
        }

        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            || value < min
            || value > max)
        {
            throw Mistake($"{Section}:{key}", $"must be a whole number from {min} to {max}");
        }

        return value;
    }

    private static InvalidOperationException Mistake(string setting, string rule) => new($"{setting} {rule}.");

    // \z, not $: a value read from a file often ends in a newline, which $ lets through.
    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,62}\z")]
    private static partial Regex ClientName();

    [GeneratedRegex(@"^[0-9a-fA-F]{64}\z")]
    private static partial Regex Sha256Hex();
}
