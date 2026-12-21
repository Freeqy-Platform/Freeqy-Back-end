using Freeqy.Domain.Moderation;

namespace Freeqy.Application.UnitTests.Moderation;

public class UserBlockDomainTests
{
    private static readonly DateTime Now = new(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Blocking_records_both_users_and_raises_user_blocked()
    {
        var blocker = Guid.NewGuid();
        var blocked = Guid.NewGuid();

        var block = UserBlock.Create(blocker, blocked, Now).Value;

        (block.BlockerId, block.BlockedId, block.CreatedAt).ShouldBe((blocker, blocked, Now));
        block.DomainEvents.ShouldHaveSingleItem().ShouldBe(new UserBlocked(blocker, blocked));
    }

    [Fact]
    public void Blocking_yourself_is_refused()
    {
        var user = Guid.NewGuid();
        UserBlock.Create(user, user, Now).Error.ShouldBe(UserBlockErrors.CannotBlockSelf);
    }
}
