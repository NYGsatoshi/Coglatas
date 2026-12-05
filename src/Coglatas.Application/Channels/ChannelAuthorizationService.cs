using Coglatas.Application.Common;
using Coglatas.Application.Common.Interfaces;
using Coglatas.Application.Groups;
using Coglatas.Domain.Enums;

namespace Coglatas.Application.Channels;

public sealed class ChannelAuthorizationService(
    IChannelRepository channels,
    IGroupRepository groups,
    IGroupAuthorizationService groupAuthorization) : IChannelAuthorizationService
{
    public async Task<bool> CanViewChannel(Guid userId, Guid channelId, CancellationToken cancellationToken = default)
    {
        var channel = await channels.GetByIdAsync(channelId, cancellationToken);
        if (channel is null || channel.Status != ChannelStatus.Active)
        {
            return false;
        }

        if (!await IsParentGroupActiveAsync(channel.GroupId, cancellationToken))
        {
            return false;
        }

        if (await groupAuthorization.CanManageGroup(userId, channel.GroupId, cancellationToken))
        {
            return true;
        }

        if (!await groupAuthorization.CanViewGroup(userId, channel.GroupId, cancellationToken))
        {
            return false;
        }

        return channel.Type switch
        {
            ChannelType.Public or ChannelType.Announcement => await groups.GetMemberAsync(channel.GroupId, userId, cancellationToken) is not null,
            ChannelType.Private or ChannelType.Confidential => await channels.GetMemberAsync(channelId, userId, cancellationToken) is not null,
            _ => false
        };
    }

    public async Task<bool> CanPostToChannel(Guid userId, Guid channelId, CancellationToken cancellationToken = default)
    {
        var channel = await channels.GetByIdAsync(channelId, cancellationToken);
        if (channel is null || !await CanViewChannel(userId, channelId, cancellationToken))
        {
            return false;
        }

        if (await groupAuthorization.CanManageGroup(userId, channel.GroupId, cancellationToken))
        {
            return true;
        }

        var groupMember = await groups.GetMemberAsync(channel.GroupId, userId, cancellationToken);
        var channelMember = await channels.GetMemberAsync(channelId, userId, cancellationToken);

        return channel.Type switch
        {
            ChannelType.Announcement => false,
            ChannelType.Public => groupMember?.Role.CanContribute() == true,
            ChannelType.Private or ChannelType.Confidential => channelMember?.Role.CanPost() == true,
            _ => false
        };
    }

    public async Task<bool> CanManageChannel(Guid userId, Guid channelId, CancellationToken cancellationToken = default)
    {
        var channel = await channels.GetByIdAsync(channelId, cancellationToken);
        if (channel is null || !await IsParentGroupActiveAsync(channel.GroupId, cancellationToken))
        {
            return false;
        }

        if (await groupAuthorization.CanManageGroup(userId, channel.GroupId, cancellationToken))
        {
            return true;
        }

        if (!await groupAuthorization.CanViewGroup(userId, channel.GroupId, cancellationToken))
        {
            return false;
        }

        var member = await channels.GetMemberAsync(channelId, userId, cancellationToken);
        return member?.Role.CanManage() == true;
    }

    // Management authority over a group must not outlive the group's active, non-deleted lifecycle state
    // for direct channel operations; CanPostToChannel also inherits this through CanViewChannel.
    private async Task<bool> IsParentGroupActiveAsync(Guid groupId, CancellationToken cancellationToken)
    {
        var group = await groups.GetByIdAsync(groupId, cancellationToken);
        return group is not null && group.Status == GroupStatus.Active && group.DeletedAt is null;
    }

    public async Task<bool> CanPinPost(Guid userId, Guid postId, CancellationToken cancellationToken = default)
    {
        var post = await channels.GetPostByIdAsync(postId, cancellationToken);
        return post is not null && await CanManageChannel(userId, post.ChannelId, cancellationToken);
    }
}
