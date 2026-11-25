using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace OpsBoard.Api.Mcp;

public static class McpAccess
{
    /// The authentication scheme, the authorization policy and the rate-limit
    /// policy share one name; all three apply to the MCP endpoint only.
    public const string Scheme = "McpClient";

    public const string Path = "/mcp";
}

/// Reads a bearer token and, when it is a configured client's, signs the request
/// in as that client. Tokens are random and long, so they are compared by their
/// SHA-256 and the configuration never holds one.
public sealed class McpTokenHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    McpSettings settings,
    McpRefusalBudget refusals,
    McpTelemetry telemetry)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    private const string Prefix = "Bearer ";
    private const int MaxTokenLength = 512;

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        // Keep this. A token is for the MCP endpoint and nothing else: read on any
        // other path it would sign its client in to the web API, writes included.
        // NoDefaultScheme already keeps this handler away from other requests; this
        // holds if that is ever undone, or if a policy elsewhere names this scheme.
        if (!Request.Path.StartsWithSegments(McpAccess.Path))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var token = header[Prefix.Length..].Trim();
        if (token.Length is 0 or > MaxTokenLength)
        {
            return Task.FromResult(AuthenticateResult.Fail("The token is not a configured client's."));
        }

        var client = Find(settings.Clients, token);
        if (client is null)
        {
            return Task.FromResult(AuthenticateResult.Fail("The token is not a configured client's."));
        }

        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, client.Name),
                new Claim(ClaimTypes.NameIdentifier, client.UserId.ToString()),
            ],
            McpAccess.Scheme);
        return Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(identity), McpAccess.Scheme)));
    }

    /// The answer to a request that brought no valid token. It is the same for a
    /// missing, a malformed and an unknown token, so it says nothing about which
    /// tokens exist; past the minute's allowance it turns into a wait.
    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        var refusal = refusals.Spend();
        telemetry.RecordRefusal(refusal.Allowed);
        if (refusal.Allowed)
        {
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            Response.Headers.WWWAuthenticate = "Bearer";
            return Task.CompletedTask;
        }

        if (refusal.FirstOver)
        {
            Logger.LogWarning(
                "More than {Limit} requests without a valid MCP token within a minute; the rest are answered 429 until it ends",
                settings.RefusalsPerMinute);
        }

        Response.StatusCode = StatusCodes.Status429TooManyRequests;
        Response.Headers.RetryAfter =
            ((long)Math.Ceiling(Math.Max(1, refusal.Wait.TotalSeconds))).ToString(CultureInfo.InvariantCulture);
        return Task.CompletedTask;
    }

    /// Every client is compared, in constant time each, so how long a refusal
    /// takes says nothing about which client came close.
    private static McpClientSettings? Find(IReadOnlyList<McpClientSettings> clients, string token)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        McpClientSettings? found = null;
        foreach (var client in clients)
        {
            if (CryptographicOperations.FixedTimeEquals(hash, client.TokenHash))
            {
                found = client;
            }
        }

        return found;
    }
}
