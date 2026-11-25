using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace OpsBoard.Api.Mcp;

/// Leaves the application without a default authentication scheme. ASP.NET Core
/// makes a lone scheme the default and runs it on every request; with this, a
/// request is signed in only where an endpoint's policy names the scheme, which
/// is the MCP endpoint and nowhere else. An endpoint that later demands sign-in
/// without naming a scheme then fails loudly instead of accepting MCP tokens.
internal sealed class NoDefaultScheme(IOptions<AuthenticationOptions> options) : AuthenticationSchemeProvider(options)
{
    private static readonly Task<AuthenticationScheme?> None = Task.FromResult<AuthenticationScheme?>(null);

    public override Task<AuthenticationScheme?> GetDefaultAuthenticateSchemeAsync() => None;

    public override Task<AuthenticationScheme?> GetDefaultChallengeSchemeAsync() => None;

    public override Task<AuthenticationScheme?> GetDefaultForbidSchemeAsync() => None;

    public override Task<AuthenticationScheme?> GetDefaultSignInSchemeAsync() => None;

    public override Task<AuthenticationScheme?> GetDefaultSignOutSchemeAsync() => None;
}
