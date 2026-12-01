using Coglatas.Application.Common;
using Coglatas.Application.Common.Interfaces;
using Coglatas.Application.Projects;
using Coglatas.Domain.Enums;

namespace Coglatas.Application.Messaging;

public sealed class ConversationAdmission(
    IMessagingRepository messaging,
    IWorkspaceRepository workspaces,
    IProjectAuthorizationService projectAuthorization,
    ICurrentTenant currentTenant,
    ITenantRepository tenants)
{
    internal async Task<bool> CanPostWorkspaceChannelAsync(
        Guid userId, Guid conversationId, Guid workspaceId, Guid? threadRootMessageId, CancellationToken cancellationToken)
    {
        var posting = await messaging.GetCurrentWorkspaceChannelPostingAsync(
            conversationId, userId, threadRootMessageId, cancellationToken);
        return posting is { IsArchived: false, IsLocked: false, CanRead: true, CanPost: true, LeftAt: null, RemovedAt: null } &&
               posting.Role != ConversationMemberRole.ReadOnly &&
               posting.WorkspaceId == workspaceId && posting.TenantId == currentTenant.TenantId &&
               (!threadRootMessageId.HasValue || posting.IsThreadRootAvailable && (posting.CanCreateThread || posting.HasDurableReplies)) &&
               await CanAdmitMemberAsync(userId, posting.WorkspaceId, projectId: null, cancellationToken, requireContribution: true);
    }

    internal async Task<bool> CanAdmitMemberAsync(Guid userId, Guid workspaceId, Guid? projectId, CancellationToken cancellationToken, bool requireContribution = false)
    {
        if (!currentTenant.IsAvailable || currentTenant.IsPlatformScope || currentTenant.TenantId == Guid.Empty)
        {
            return false;
        }

        var membership = await tenants.GetCurrentTenantUserAsync(currentTenant.TenantId, userId, cancellationToken);
        if (membership is not
            {
                Status: TenantUserStatus.Active,
                User: { Status: UserStatus.Active, DeletedAt: null },
                Tenant: { Status: TenantStatus.Active, DeletedAt: null }
            })
        {
            return false;
        }

        // Project-bound admission retains the Project authorization boundary;
        // it does not invent a separate Workspace-membership requirement.
        if (projectId.HasValue)
        {
            return await projectAuthorization.CanViewProject(userId, projectId.Value, cancellationToken);
        }

        var workspace = await workspaces.GetCurrentByIdAsync(workspaceId, cancellationToken);
        if (workspace is not { Status: WorkspaceStatus.Active, DeletedAt: null })
        {
            return false;
        }

        var workspaceMember = await workspaces.GetCurrentMemberAsync(workspaceId, userId, cancellationToken);
        return workspaceMember is { Status: MembershipStatus.Active } &&
               (!requireContribution || workspaceMember.Role.CanContribute() || membership.User.SystemRole == SystemRole.SystemAdmin);
    }
}
