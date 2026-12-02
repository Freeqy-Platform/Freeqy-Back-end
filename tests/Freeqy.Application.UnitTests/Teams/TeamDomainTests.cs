using Freeqy.Domain.Common;
using Freeqy.Domain.Teams;

namespace Freeqy.Application.UnitTests.Teams;

public class TeamDomainTests
{
    private static readonly DateTime Now = new(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc);
    private readonly Guid _owner = Guid.NewGuid();

    private Team NewTeam() => Team.Create("  Code   Crafters ", null, TeamVisibility.Public, _owner, Now);

    private (Team Team, Guid Member) TeamWithMember(TeamRole role = TeamRole.Member)
    {
        var team = NewTeam();
        var member = Guid.NewGuid();
        var invitation = team.Invite(_owner, member, role, Now).Value;
        team.Accept(invitation.Id, member, Now).IsSuccess.ShouldBeTrue();
        return (team, member);
    }

    [Fact]
    public void Creator_is_the_only_owner_and_name_is_cleaned()
    {
        var team = NewTeam();

        team.Name.ShouldBe("Code Crafters");
        team.NormalizedName.ShouldBe("CODE CRAFTERS");
        team.OwnerId.ShouldBe(_owner);
        team.Members.ShouldHaveSingleItem().Role.ShouldBe(TeamRole.Owner);
    }

    [Fact]
    public void Accepting_an_invitation_adds_the_member_with_the_invited_role()
    {
        var (team, member) = TeamWithMember(TeamRole.Admin);

        team.MemberOf(member)!.Role.ShouldBe(TeamRole.Admin);
        team.Invitations.ShouldHaveSingleItem().Status.ShouldBe(InvitationStatus.Accepted);
        team.DomainEvents.OfType<TeamMemberJoined>().ShouldHaveSingleItem().UserId.ShouldBe(member);
    }

    [Fact]
    public void Invitations_expire()
    {
        var team = NewTeam();
        var invitee = Guid.NewGuid();
        var invitation = team.Invite(_owner, invitee, TeamRole.Member, Now).Value;

        team.Accept(invitation.Id, invitee, Now + Team.InvitationLifetime).Error.ShouldBe(TeamErrors.InvitationNotPending);
    }

    [Fact]
    public void Duplicate_invitations_and_existing_members_are_rejected()
    {
        var (team, member) = TeamWithMember();
        var invitee = Guid.NewGuid();

        team.Invite(_owner, invitee, TeamRole.Member, Now).IsSuccess.ShouldBeTrue();
        team.Invite(_owner, invitee, TeamRole.Member, Now).Error.ShouldBe(TeamErrors.AlreadyInvited);
        team.Invite(_owner, member, TeamRole.Member, Now).Error.ShouldBe(TeamErrors.AlreadyMember);
    }

    [Fact]
    public void Members_cannot_invite_and_admins_cannot_invite_admins()
    {
        var (team, member) = TeamWithMember();
        team.Invite(member, Guid.NewGuid(), TeamRole.Member, Now).Error.ShouldBe(TeamErrors.NotAllowed);

        team.ChangeRole(_owner, member, TeamRole.Admin).IsSuccess.ShouldBeTrue();
        team.Invite(member, Guid.NewGuid(), TeamRole.Member, Now).IsSuccess.ShouldBeTrue();
        team.Invite(member, Guid.NewGuid(), TeamRole.Admin, Now).Error.ShouldBe(TeamErrors.NotAllowed);
        team.Invite(_owner, Guid.NewGuid(), TeamRole.Owner, Now).Error.ShouldBe(TeamErrors.InvalidRole);
    }

    [Fact]
    public void Owner_cannot_leave_but_can_transfer_ownership()
    {
        var (team, member) = TeamWithMember();

        team.Leave(_owner).Error.ShouldBe(TeamErrors.OwnerCannotLeave);
        team.TransferOwnership(member, member).Error.ShouldBe(TeamErrors.NotAllowed);

        team.TransferOwnership(_owner, member).IsSuccess.ShouldBeTrue();
        team.OwnerId.ShouldBe(member);
        team.MemberOf(_owner)!.Role.ShouldBe(TeamRole.Admin);
        team.Leave(_owner).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void Admins_remove_members_but_not_other_admins_or_the_owner()
    {
        var (team, admin) = TeamWithMember(TeamRole.Admin);
        var otherAdmin = Guid.NewGuid();
        var member = Guid.NewGuid();
        team.Accept(team.Invite(_owner, otherAdmin, TeamRole.Admin, Now).Value.Id, otherAdmin, Now);
        team.Accept(team.Invite(_owner, member, TeamRole.Member, Now).Value.Id, member, Now);

        team.RemoveMember(admin, otherAdmin).Error.ShouldBe(TeamErrors.NotAllowed);
        team.RemoveMember(admin, _owner).Error.ShouldBe(TeamErrors.NotAllowed);
        team.RemoveMember(admin, member).IsSuccess.ShouldBeTrue();
        team.RemoveMember(_owner, otherAdmin).IsSuccess.ShouldBeTrue();
        team.Members.Count.ShouldBe(2);
    }

    [Fact]
    public void Private_teams_are_visible_to_members_only()
    {
        var team = Team.Create("Secret", null, TeamVisibility.Private, _owner, Now);

        team.IsVisibleTo(_owner).ShouldBeTrue();
        team.IsVisibleTo(Guid.NewGuid()).ShouldBeFalse();
        team.IsVisibleTo(null).ShouldBeFalse();
    }
}
