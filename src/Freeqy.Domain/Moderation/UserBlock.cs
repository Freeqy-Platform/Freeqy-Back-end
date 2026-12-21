using Freeqy.Domain.Common;

namespace Freeqy.Domain.Moderation;

/// <summary>
/// <paramref name="BlockerId"/> blocked <paramref name="BlockedId"/>. Handlers cancel what was pending between them.
/// </summary>
public sealed record UserBlocked(Guid BlockerId, Guid BlockedId) : IDomainEvent;

public static class UserBlockErrors
{
    public static readonly Error CannotBlockSelf = Error.Validation("UserBlock.CannotBlockSelf", "You can't block yourself.");
    public static readonly Error TooMany = Error.Conflict("UserBlock.TooMany", $"You can block at most {UserBlock.MaxPerUser} users.");

    /// <summary>
    /// An action between two users where one blocked the other (an invitation, an endorsement, a join request on an
    /// opening the blocker manages). It doesn't say who blocked whom.
    /// </summary>
    public static readonly Error Blocked = Error.Forbidden("UserBlock.Blocked", "You can't interact with this user.");
}

/// <summary>
/// One user blocking another. The effect is mutual (neither can start a DM, invite, endorse or find the other), but only
/// the blocker sees it in their list and can lift it. Hard delete on unblock.
/// </summary>
public sealed class UserBlock : Entity
{
    public const int MaxPerUser = 500;

    private UserBlock() { }

    public Guid BlockerId { get; private set; }
    public Guid BlockedId { get; private set; }
    public DateTime CreatedAt { get; private set; }

    public static Result<UserBlock> Create(Guid blockerId, Guid blockedId, DateTime now)
    {
        if (blockerId == blockedId)
            return UserBlockErrors.CannotBlockSelf;

        var block = new UserBlock { BlockerId = blockerId, BlockedId = blockedId, CreatedAt = now };
        block.Raise(new UserBlocked(blockerId, blockedId));
        return block;
    }
}
