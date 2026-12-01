using Coglatas.Application.Groups;
using Coglatas.Application.Workspaces;
using Coglatas.Domain.Entities;

namespace Coglatas.Application.Announcements;

internal static class AnnouncementScopeAuthorization
{
    internal static async Task<bool> CanManageAllTargetsAsync(
        IAnnouncementDistributionStore distributionStore,
        Announcement announcement,
        Func<AnnouncementDraftTargetRequest, Task<bool>> canManageTarget,
        Func<AnnouncementDraftTargetRequest, Task<bool>> canManageLegacyScope,
        CancellationToken cancellationToken)
    {
        var targets = await distributionStore.GetAnnouncementTargetsAsync(
            announcement.TenantId, announcement.Id, cancellationToken);
        if (targets.Count == 0)
        {
            return await canManageLegacyScope(new AnnouncementDraftTargetRequest(
                announcement.WorkspaceId, announcement.GroupId, announcement.ChannelId));
        }

        // Shared content and the combined recipient cohort span every published scope.
        foreach (var target in targets)
        {
            if (!IsScopedTarget(target) || !await canManageTarget(target))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool IsScopedTarget(AnnouncementDraftTargetRequest target) =>
        target.WorkspaceId.HasValue && (!target.ChannelId.HasValue || target.GroupId.HasValue);

    internal static async Task<bool> CanCreateWorkspaceAsync(
        IWorkspaceAuthorizationService workspaceAuthorization,
        Guid userId,
        Guid workspaceId,
        Func<Guid, CancellationToken, Task<bool>> isElevatedUser,
        CancellationToken cancellationToken)
    {
        if (await workspaceAuthorization.CanManageWorkspace(userId, workspaceId, cancellationToken))
        {
            return true;
        }

        return await isElevatedUser(userId, cancellationToken) &&
            await workspaceAuthorization.CanViewWorkspace(userId, workspaceId, cancellationToken);
    }

    internal static async Task<bool> CanCreateGroupAsync(
        IGroupAuthorizationService groupAuthorization,
        Guid userId,
        Guid groupId,
        Func<Guid, CancellationToken, Task<bool>> isElevatedUser,
        CancellationToken cancellationToken)
    {
        if (await groupAuthorization.CanManageGroup(userId, groupId, cancellationToken))
        {
            return true;
        }

        return await isElevatedUser(userId, cancellationToken) &&
            await groupAuthorization.CanViewGroup(userId, groupId, cancellationToken);
    }
}
