using Microsoft.EntityFrameworkCore;
using OpsBoard.Application.Identity;
using OpsBoard.Infrastructure.Persistence;

namespace OpsBoard.Infrastructure.Identity;

/// Looks a user up as the application sees one: who they are, which organization
/// they belong to, and their role.
public sealed class StoredUsers(OpsBoardDbContext db)
{
    /// Null when there is no such user, or when the team that places the user in
    /// an organization is not in that organization.
    public async Task<CurrentUser?> FindAsync(Guid userId, CancellationToken cancellationToken)
    {
        var user = await db.Users.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == userId, cancellationToken);
        if (user is null)
        {
            return null;
        }

        var teamOk = await db.Teams.AsNoTracking()
            .AnyAsync(x => x.Id == user.TeamId && x.OrganizationId == user.OrganizationId, cancellationToken);
        return teamOk ? new CurrentUser(user.Id, user.OrganizationId, user.Role) : null;
    }
}
