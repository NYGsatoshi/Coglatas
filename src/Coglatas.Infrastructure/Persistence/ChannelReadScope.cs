using Coglatas.Domain.Entities;
using Coglatas.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Coglatas.Infrastructure.Persistence;

/// <summary>
/// SQL-translatable Channel read scope. Parent Workspace authorization and
/// Group lifecycle are mandatory before any child membership can grant access.
/// </summary>
public static class ChannelReadScope
{
    public static IQueryable<Channel> VisibleChannelsFor(this AppDbContext dbContext, Guid userId)
    {
        var activeSystemAdminIds = dbContext.Users
            .AsNoTracking()
            .Where(user =>
                user.Id == userId &&
                user.SystemRole == SystemRole.SystemAdmin &&
                user.Status == UserStatus.Active &&
                user.DeletedAt == null)
            .Select(user => user.Id);

        var readableWorkspaceIds = dbContext.Workspaces
            .AsNoTracking()
            .Where(workspace =>
                workspace.DeletedAt == null &&
                ((workspace.Status == WorkspaceStatus.Active &&
                  (activeSystemAdminIds.Contains(userId) ||
                   dbContext.WorkspaceMembers.Any(member =>
                       member.WorkspaceId == workspace.Id &&
                       member.UserId == userId &&
                       member.Status == MembershipStatus.Active))) ||
                 (workspace.Status == WorkspaceStatus.Archived &&
                  dbContext.WorkspaceMembers.Any(member =>
                      member.WorkspaceId == workspace.Id &&
                      member.UserId == userId &&
                      member.Status == MembershipStatus.Active))))
            .Select(workspace => workspace.Id);

        var manageableWorkspaceIds = dbContext.Workspaces
            .AsNoTracking()
            .Where(workspace =>
                workspace.DeletedAt == null &&
                workspace.Status == WorkspaceStatus.Active &&
                (activeSystemAdminIds.Contains(userId) ||
                 dbContext.WorkspaceMembers.Any(member =>
                     member.WorkspaceId == workspace.Id &&
                     member.UserId == userId &&
                     member.Status == MembershipStatus.Active &&
                     (member.Role == WorkspaceRole.Owner || member.Role == WorkspaceRole.Admin))))
            .Select(workspace => workspace.Id);

        return dbContext.Channels
            .AsNoTracking()
            .Where(channel =>
                channel.DeletedAt == null &&
                channel.Status == ChannelStatus.Active &&
                readableWorkspaceIds.Contains(channel.WorkspaceId) &&
                dbContext.Groups.Any(group =>
                    group.Id == channel.GroupId &&
                    group.TenantId == channel.TenantId &&
                    group.WorkspaceId == channel.WorkspaceId &&
                    group.DeletedAt == null &&
                    group.Status == GroupStatus.Active) &&
                (manageableWorkspaceIds.Contains(channel.WorkspaceId) ||
                 dbContext.GroupMembers.Any(member =>
                     member.TenantId == channel.TenantId &&
                     member.GroupId == channel.GroupId &&
                     member.UserId == userId &&
                     (member.Role == GroupRole.Owner || member.Role == GroupRole.Admin)) ||
                 ((channel.Type == ChannelType.Public || channel.Type == ChannelType.Announcement) &&
                  dbContext.GroupMembers.Any(member =>
                      member.TenantId == channel.TenantId &&
                      member.GroupId == channel.GroupId &&
                      member.UserId == userId)) ||
                 ((channel.Type == ChannelType.Private || channel.Type == ChannelType.Confidential) &&
                  dbContext.ChannelMembers.Any(member =>
                      member.TenantId == channel.TenantId &&
                      member.ChannelId == channel.Id &&
                      member.UserId == userId))));
    }
}
