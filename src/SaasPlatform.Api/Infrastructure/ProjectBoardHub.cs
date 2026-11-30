using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using SaasPlatform.Application.Common;

namespace SaasPlatform.Api.Infrastructure;

public interface IProjectBoardClient
{
    Task BoardChanged();
}

[Authorize]
public class ProjectBoardHub(IApplicationDbContext db, ICurrentTenant tenant, ICurrentUser user) : Hub<IProjectBoardClient>
{
    public const string Path = "/api/hubs/project-board";
    private const string RoomKey = "board";

    public static string Room(Guid tenantId, Guid projectId) => $"board:{tenantId:N}:{projectId:N}";

    public async Task<bool> WatchProject(Guid projectId)
    {
        var ct = Context.ConnectionAborted;
        if (tenant.TenantId is not { } tenantId || user.UserId is not { } userId
            || !await db.Users.AnyAsync(u => u.Id == userId, ct)
            || !await db.Projects.AnyAsync(p => p.Id == projectId, ct))
            return false;

        var room = Room(tenantId, projectId);
        if (Context.Items.TryGetValue(RoomKey, out var value) && value is string previous && previous != room)
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, previous, ct);
        await Groups.AddToGroupAsync(Context.ConnectionId, room, ct);
        Context.Items[RoomKey] = room;
        return true;
    }
}
