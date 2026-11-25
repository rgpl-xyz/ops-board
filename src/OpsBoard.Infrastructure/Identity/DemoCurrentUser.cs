using Microsoft.Extensions.Configuration;
using OpsBoard.Application.Errors;
using OpsBoard.Application.Identity;

namespace OpsBoard.Infrastructure.Identity;

public sealed class DemoCurrentUser(
    StoredUsers users,
    IConfiguration configuration) : ICurrentUser
{
    private CurrentUser? _cached;

    public async Task<CurrentUser> GetAsync(CancellationToken cancellationToken)
    {
        if (_cached is not null)
        {
            return _cached;
        }

        var enabledText = configuration["Demo:Enabled"];
        var enabled = enabledText is null || bool.TryParse(enabledText, out var flag) && flag;
        if (!enabled)
        {
            throw new IdentityUnavailableException();
        }

        var userIdText = configuration["Demo:UserId"];
        if (!Guid.TryParse(userIdText, out var userId) || userId == Guid.Empty)
        {
            throw new IdentityUnavailableException();
        }

        _cached = await users.FindAsync(userId, cancellationToken) ?? throw new IdentityUnavailableException();
        return _cached;
    }
}
