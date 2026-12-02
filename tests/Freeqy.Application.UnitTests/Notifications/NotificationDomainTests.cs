using Freeqy.Domain.Common;
using Freeqy.Domain.Notifications;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;

namespace Freeqy.Application.UnitTests.Notifications;

public class NotificationDomainTests
{
    private static readonly DateTime Now = new(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc);
    private readonly Guid _user = Guid.NewGuid();
    private readonly Guid _actor = Guid.NewGuid();

    private NotificationContent Message(string body) =>
        new(NotificationType.NewMessage, "Ali Hassan", body, ActorId: _actor, ConversationId: Guid.NewGuid());

    [Fact]
    public void A_new_notification_is_unread_with_one_event()
    {
        var notification = Notification.Create(_user, Message("hi"), Now);

        notification.RecipientId.ShouldBe(_user);
        notification.IsRead.ShouldBeFalse();
        notification.Count.ShouldBe(1);
        notification.CreatedAt.ShouldBe(Now);
        notification.OccurredAt.ShouldBe(Now);
    }

    [Fact]
    public void Repeating_folds_a_new_event_into_the_notification()
    {
        var notification = Notification.Create(_user, Message("first"), Now);
        var other = Guid.NewGuid();

        notification.Repeat(Message("second") with { ActorId = other }, Now.AddMinutes(5));

        notification.Count.ShouldBe(2);
        notification.Body.ShouldBe("second");
        notification.ActorId.ShouldBe(other);
        notification.CreatedAt.ShouldBe(Now);
        notification.OccurredAt.ShouldBe(Now.AddMinutes(5));
    }

    [Fact]
    public void Read_notifications_take_no_new_events()
    {
        var notification = Notification.Create(_user, Message("first"), Now);
        notification.MarkRead(Now).ShouldBeTrue();

        Should.Throw<InvalidOperationException>(() => notification.Repeat(Message("second"), Now));
    }

    [Fact]
    public void Marking_read_twice_keeps_the_first_time()
    {
        var notification = Notification.Create(_user, Message("hi"), Now);

        notification.MarkRead(Now).ShouldBeTrue();
        notification.MarkRead(Now.AddHours(1)).ShouldBeFalse();
        notification.ReadAt.ShouldBe(Now);
    }

    [Fact]
    public void Long_text_is_cut_to_the_column_size()
    {
        var notification = Notification.Create(_user, Message(new string('x', 2000)) with { Title = new string('t', 900) }, Now);

        notification.Body.Length.ShouldBe(Notification.BodyMaxLength);
        notification.Body.ShouldEndWith("…");
        notification.Title.Length.ShouldBe(Notification.TitleMaxLength);
    }

    [Theory]
    [InlineData(NotificationType.TeamInvitationReceived, false)]
    [InlineData(NotificationType.ProjectInvitationReceived, false)]
    [InlineData(NotificationType.NewMessage, true)]
    [InlineData(NotificationType.InvitationAccepted, true)]
    [InlineData(NotificationType.TeamDeleted, true)]
    public void Only_invitations_cannot_be_turned_off(NotificationType type, bool canBeDisabled) =>
        NotificationTypes.CanBeDisabled(type).ShouldBe(canBeDisabled);

    [Fact]
    public void Turning_off_an_invitation_type_is_forbidden()
    {
        var created = NotificationPreference.Create(_user, NotificationType.TeamInvitationReceived, enabled: false);

        created.IsFailure.ShouldBeTrue();
        created.Error.Type.ShouldBe(ErrorType.Forbidden);
        created.Error.Code.ShouldBe("Notification.CannotDisable");
    }

    [Fact]
    public void Other_types_can_be_turned_off_and_on()
    {
        var preference = NotificationPreference.Create(_user, NotificationType.NewMessage, enabled: false).Value;
        preference.Enabled.ShouldBeFalse();

        preference.Set(true).IsSuccess.ShouldBeTrue();
        preference.Enabled.ShouldBeTrue();
    }
}

/// <summary>The events Notifications listens to carry who did what.</summary>
public class NotificationSourceEventTests
{
    private static readonly DateTime Now = new(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc);
    private readonly Guid _owner = Guid.NewGuid();
    private readonly Guid _member = Guid.NewGuid();

    private Team TeamWithInvitation(out TeamInvitation invitation)
    {
        var team = Team.Create("Crafters", null, TeamVisibility.Public, _owner, Now);
        invitation = team.Invite(_owner, _member, TeamRole.Member, Now).Value;
        return team;
    }

    [Fact]
    public void Team_join_carries_the_invitation_and_inviter()
    {
        var team = TeamWithInvitation(out var invitation);
        team.Accept(invitation.Id, _member, Now).IsSuccess.ShouldBeTrue();

        team.DomainEvents.OfType<TeamMemberJoined>().ShouldHaveSingleItem()
            .ShouldBe(new TeamMemberJoined(team.Id, _member, _owner, InvitationId: invitation.Id));
    }

    [Fact]
    public void Declining_a_team_invitation_raises_an_event_for_the_inviter()
    {
        var team = TeamWithInvitation(out var invitation);
        team.Decline(invitation.Id, _member, Now).IsSuccess.ShouldBeTrue();

        team.DomainEvents.OfType<TeamInvitationDeclined>().ShouldHaveSingleItem()
            .ShouldBe(new TeamInvitationDeclined(team.Id, invitation.Id, _member, _owner));
    }

    [Fact]
    public void Removal_names_the_remover_but_leaving_does_not()
    {
        var team = TeamWithInvitation(out var invitation);
        team.Accept(invitation.Id, _member, Now);
        var other = Guid.NewGuid();
        team.Accept(team.Invite(_owner, other, TeamRole.Member, Now).Value.Id, other, Now);

        team.RemoveMember(_owner, _member).IsSuccess.ShouldBeTrue();
        team.Leave(other).IsSuccess.ShouldBeTrue();

        var left = team.DomainEvents.OfType<TeamMemberLeft>().ToList();
        left.ShouldContain(new TeamMemberLeft(team.Id, _member, _owner));
        left.ShouldContain(new TeamMemberLeft(team.Id, other, null));
    }

    [Fact]
    public void Team_role_changes_and_deletion_carry_the_actor()
    {
        var team = TeamWithInvitation(out var invitation);
        team.Accept(invitation.Id, _member, Now);

        team.ChangeRole(_owner, _member, TeamRole.Admin).IsSuccess.ShouldBeTrue();
        team.Delete(_owner).IsSuccess.ShouldBeTrue();

        team.DomainEvents.OfType<TeamMemberRoleChanged>().ShouldHaveSingleItem().ChangedById.ShouldBe(_owner);
        var deleted = team.DomainEvents.OfType<TeamDeleted>().ShouldHaveSingleItem();
        deleted.DeletedById.ShouldBe(_owner);
        deleted.MemberIds.ShouldBe([_owner, _member], ignoreOrder: true);
    }

    [Fact]
    public void Project_events_carry_the_actor()
    {
        var details = new ProjectDetails("Graduation", null, ProjectVisibility.Public, Guid.NewGuid(), []);
        var project = Project.CreateForUser(details, _owner, Now);
        var owner = project.ActorFor(_owner, null);

        var invitation = project.Invite(owner, _member, ProjectRole.Member, Now).Value;
        project.Accept(invitation.Id, _member, Now).IsSuccess.ShouldBeTrue();
        project.ChangeRole(owner, _member, ProjectRole.Lead).IsSuccess.ShouldBeTrue();
        project.RemoveMember(owner, _member).IsSuccess.ShouldBeTrue();

        var declined = Guid.NewGuid();
        var second = project.Invite(owner, declined, ProjectRole.Member, Now).Value;
        project.Decline(second.Id, declined, Now).IsSuccess.ShouldBeTrue();
        project.Delete(owner).IsSuccess.ShouldBeTrue();

        project.DomainEvents.OfType<ProjectMemberJoined>().ShouldHaveSingleItem()
            .ShouldBe(new ProjectMemberJoined(project.Id, _member, _owner, InvitationId: invitation.Id));
        project.DomainEvents.OfType<ProjectMemberRoleChanged>().ShouldHaveSingleItem()
            .ShouldBe(new ProjectMemberRoleChanged(project.Id, _member, ProjectRole.Lead, _owner));
        project.DomainEvents.OfType<ProjectMemberLeft>().ShouldHaveSingleItem()
            .ShouldBe(new ProjectMemberLeft(project.Id, _member, _owner));
        project.DomainEvents.OfType<ProjectInvitationDeclined>().ShouldHaveSingleItem()
            .ShouldBe(new ProjectInvitationDeclined(project.Id, second.Id, declined, _owner));
        project.DomainEvents.OfType<ProjectDeleted>().ShouldHaveSingleItem().MemberIds.ShouldBe([_owner]);
    }
}
