using System.Security.Claims;
using OpsBoard.Application.Errors;
using OpsBoard.Application.Identity;
using OpsBoard.Infrastructure.Identity;

namespace OpsBoard.Api.Mcp;

/// Who a request acts as once MCP is on. A request signed in as an MCP client is
/// that client's configured user and never the demonstration user; every other
/// request is the demonstration user, exactly as before.
public sealed class RequestCurrentUser(
    IHttpContextAccessor accessor,
    DemoCurrentUser demonstration,
    StoredUsers users) : ICurrentUser
{
    private CurrentUser? _client;

    public async Task<CurrentUser> GetAsync(CancellationToken cancellationToken)
    {
        // Checked first: once a request has been served as a client it stays that
        // client, even if the request itself can no longer be seen from here.
        if (_client is not null)
        {
            return _client;
        }

        var identity = accessor.HttpContext?.User.Identities.FirstOrDefault(
            candidate => candidate.IsAuthenticated && candidate.AuthenticationType == McpAccess.Scheme);
        if (identity is null)
        {
            return await demonstration.GetAsync(cancellationToken);
        }

        if (!Guid.TryParse(identity.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var userId))
        {
            throw new IdentityUnavailableException();
        }

        _client = await users.FindAsync(userId, cancellationToken) ?? throw new IdentityUnavailableException();
        return _client;
    }
}
