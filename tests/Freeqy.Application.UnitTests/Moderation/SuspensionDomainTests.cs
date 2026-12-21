using Freeqy.Domain.Files;
using Freeqy.Domain.Kanban;
using Freeqy.Domain.Messaging;
using Freeqy.Domain.Openings;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Showcases;
using Freeqy.Domain.Teams;

namespace Freeqy.Application.UnitTests.Moderation;

public class SuspensionDomainTests
{
    private static readonly DateTime Now = new(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
    private readonly Guid _owner = Guid.NewGuid();

    private static ProjectDetails Details(ProjectVisibility visibility = ProjectVisibility.Public) =>
        new("Smart Campus", "Graduation project", visibility, Guid.NewGuid(), []);

    private Project NewProject(ProjectVisibility visibility = ProjectVisibility.Public) =>
        Project.CreateForUser(Details(visibility), _owner, Now);

    private ProjectActor Owner(Project project) => project.ActorFor(_owner, null);

    private Guid AddMember(Project project)
    {
        var member = Guid.NewGuid();
        var invitation = project.Invite(Owner(project), member, ProjectRole.Member, Now).Value;
        project.Accept(invitation.Id, member, Now).IsSuccess.ShouldBeTrue();
        return member;
    }

    private Guid AddSupervisor(Project project)
    {
        var supervisor = Guid.NewGuid();
        const string email = "doctor@uni.test";
        var invitation = project.InviteSupervisor(Owner(project), email, email.ToUpperInvariant(), Now).Value;
        project.AcceptSupervisorInvitation(invitation.Id, project.ActorFor(supervisor, null), email.ToUpperInvariant(), Now).IsSuccess.ShouldBeTrue();
        return supervisor;
    }

    private Team NewTeam(TeamVisibility visibility = TeamVisibility.Public) =>
        Team.Create("Code Crafters", null, visibility, _owner, Now);

    private Guid AddMember(Team team)
    {
        var member = Guid.NewGuid();
        var invitation = team.Invite(_owner, member, TeamRole.Member, Now).Value;
        team.Accept(invitation.Id, member, Now).IsSuccess.ShouldBeTrue();
        return member;
    }

    // ---------- Project ----------

    [Fact]
    public void Project_suspend_and_unsuspend_are_idempotent()
    {
        var project = NewProject();
        project.IsSuspended.ShouldBeFalse();
        project.IsPublic.ShouldBeTrue();

        project.Suspend(Now);
        project.Suspend(Now.AddDays(1));
        (project.IsSuspended, project.SuspendedAt, project.IsPublic).ShouldBe((true, (DateTime?)Now, false));

        project.Unsuspend();
        project.Unsuspend();
        (project.IsSuspended, project.SuspendedAt, project.IsPublic).ShouldBe((false, (DateTime?)null, true));
    }

    [Fact]
    public void A_private_project_is_never_public()
    {
        var project = NewProject(ProjectVisibility.Private);
        project.IsPublic.ShouldBeFalse();
        project.Suspend(Now);
        project.IsPublic.ShouldBeFalse();
    }

    [Fact]
    public void A_suspended_public_project_is_hidden_from_outsiders_but_not_from_members_or_supervisors()
    {
        var project = NewProject();
        var member = AddMember(project);
        var supervisor = AddSupervisor(project);
        var outsider = Guid.NewGuid();

        project.IsVisibleTo(project.ActorFor(outsider, null)).ShouldBeTrue();

        project.Suspend(Now);
        project.IsVisibleTo(project.ActorFor(outsider, null)).ShouldBeFalse();
        project.IsVisibleTo(Owner(project)).ShouldBeTrue();
        project.IsVisibleTo(project.ActorFor(member, null)).ShouldBeTrue();
        project.IsVisibleTo(project.ActorFor(supervisor, null)).ShouldBeTrue();

        project.Unsuspend();
        project.IsVisibleTo(project.ActorFor(outsider, null)).ShouldBeTrue();
    }

    [Fact]
    public void A_suspended_project_is_read_only_until_unsuspended()
    {
        var project = NewProject();
        var invitee = Guid.NewGuid();
        var invitation = project.Invite(Owner(project), invitee, ProjectRole.Member, Now).Value;
        var applicant = Guid.NewGuid();

        project.Suspend(Now);

        project.Update(Owner(project), Details()).Error.ShouldBe(ProjectErrors.Suspended);
        project.ChangeStatus(Owner(project), ProjectStatus.Active).Error.ShouldBe(ProjectErrors.Suspended);
        project.Invite(Owner(project), Guid.NewGuid(), ProjectRole.Member, Now).Error.ShouldBe(ProjectErrors.Suspended);
        project.Accept(invitation.Id, invitee, Now).Error.ShouldBe(ProjectErrors.Suspended);
        project.JoinBlocker(applicant).ShouldBe(ProjectErrors.Suspended);
        project.AddMemberFromRequest(Owner(project), applicant, Guid.NewGuid(), Now).Error.ShouldBe(ProjectErrors.Suspended);
        project.Status.ShouldBe(ProjectStatus.Planning);
        project.Members.Count.ShouldBe(1);

        project.Unsuspend();

        project.Update(Owner(project), Details()).IsSuccess.ShouldBeTrue();
        project.ChangeStatus(Owner(project), ProjectStatus.Active).IsSuccess.ShouldBeTrue();
        project.Invite(Owner(project), Guid.NewGuid(), ProjectRole.Member, Now).IsSuccess.ShouldBeTrue();
        project.Accept(invitation.Id, invitee, Now).IsSuccess.ShouldBeTrue();
        project.JoinBlocker(applicant).ShouldBeNull();
        project.AddMemberFromRequest(Owner(project), applicant, Guid.NewGuid(), Now).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void A_suspended_projects_board_is_read_only()
    {
        var project = NewProject();
        BoardScope.ForProject(project, null).IsReadOnly.ShouldBeFalse();

        project.Suspend(Now);
        var scope = BoardScope.ForProject(project, null);
        scope.IsReadOnly.ShouldBeTrue();
        scope.IsPublic.ShouldBeFalse();
        scope.CanChange(_owner).ShouldBe(TaskErrors.BoardReadOnly);

        project.Unsuspend();
        BoardScope.ForProject(project, null).CanChange(_owner).ShouldBeNull();
    }

    [Fact]
    public void A_suspended_project_cannot_host_openings()
    {
        var project = NewProject();
        OpeningScope.ForProject(project, null).HostBlocker.ShouldBeNull();

        project.Suspend(Now);
        var scope = OpeningScope.ForProject(project, null);
        scope.HostBlocker.ShouldBe(ProjectErrors.Suspended);
    }

    [Fact]
    public void Suspension_wins_over_archived_for_openings()
    {
        var project = NewProject();
        project.ChangeStatus(Owner(project), ProjectStatus.Archived).IsSuccess.ShouldBeTrue();
        OpeningScope.ForProject(project, null).HostBlocker.ShouldBe(ProjectErrors.Archived);

        project.Suspend(Now);
        OpeningScope.ForProject(project, null).HostBlocker.ShouldBe(ProjectErrors.Suspended);
    }

    [Fact]
    public void The_showcase_of_a_suspended_project_is_not_live()
    {
        var project = NewProject();
        project.ChangeStatus(Owner(project), ProjectStatus.Completed).IsSuccess.ShouldBeTrue();
        ShowcaseRules.IsLive(true, project).ShouldBeTrue();
        ShowcaseRules.IsLive(false, project).ShouldBeFalse();

        project.Suspend(Now);
        ShowcaseRules.IsLive(true, project).ShouldBeFalse();

        project.Unsuspend();
        ShowcaseRules.IsLive(true, project).ShouldBeTrue();
    }

    // ---------- Team ----------

    [Fact]
    public void Team_suspend_and_unsuspend_are_idempotent()
    {
        var team = NewTeam();
        team.IsPublic.ShouldBeTrue();

        team.Suspend(Now);
        team.Suspend(Now.AddDays(1));
        (team.IsSuspended, team.SuspendedAt, team.IsPublic).ShouldBe((true, (DateTime?)Now, false));

        team.Unsuspend();
        team.Unsuspend();
        (team.IsSuspended, team.SuspendedAt, team.IsPublic).ShouldBe((false, (DateTime?)null, true));

        NewTeam(TeamVisibility.Private).IsPublic.ShouldBeFalse();
    }

    [Fact]
    public void A_suspended_public_team_is_hidden_from_outsiders_but_not_from_members()
    {
        var team = NewTeam();
        var member = AddMember(team);

        team.Suspend(Now);
        team.IsVisibleTo(Guid.NewGuid()).ShouldBeFalse();
        team.IsVisibleTo(null).ShouldBeFalse();
        team.IsVisibleTo(_owner).ShouldBeTrue();
        team.IsVisibleTo(member).ShouldBeTrue();

        team.Unsuspend();
        team.IsVisibleTo(null).ShouldBeTrue();
    }

    [Fact]
    public void A_suspended_team_is_read_only_until_unsuspended()
    {
        var team = NewTeam();
        var applicant = Guid.NewGuid();

        team.Suspend(Now);

        team.Update(_owner, "New name", null, TeamVisibility.Public).Error.ShouldBe(TeamErrors.Suspended);
        team.Invite(_owner, Guid.NewGuid(), TeamRole.Member, Now).Error.ShouldBe(TeamErrors.Suspended);
        team.JoinBlocker(applicant).ShouldBe(TeamErrors.Suspended);
        team.AddMemberFromRequest(_owner, applicant, Guid.NewGuid(), Now).Error.ShouldBe(TeamErrors.Suspended);
        team.Members.Count.ShouldBe(1);

        team.Unsuspend();

        team.Update(_owner, "New name", null, TeamVisibility.Public).IsSuccess.ShouldBeTrue();
        team.Invite(_owner, Guid.NewGuid(), TeamRole.Member, Now).IsSuccess.ShouldBeTrue();
        team.JoinBlocker(applicant).ShouldBeNull();
        team.AddMemberFromRequest(_owner, applicant, Guid.NewGuid(), Now).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void A_pending_team_invitation_cannot_be_accepted_while_suspended()
    {
        var team = NewTeam();
        var invitee = Guid.NewGuid();
        var invitation = team.Invite(_owner, invitee, TeamRole.Member, Now).Value;

        team.Suspend(Now);
        team.Accept(invitation.Id, invitee, Now).Error.ShouldBe(TeamErrors.Suspended);
        team.IsMember(invitee).ShouldBeFalse();

        team.Unsuspend();
        team.Accept(invitation.Id, invitee, Now).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void A_suspended_team_cannot_host_openings()
    {
        var team = NewTeam();
        OpeningScope.ForTeam(team).HostBlocker.ShouldBeNull();

        team.Suspend(Now);
        OpeningScope.ForTeam(team).HostBlocker.ShouldBe(TeamErrors.Suspended);

        team.Unsuspend();
        OpeningScope.ForTeam(team).HostBlocker.ShouldBeNull();
    }

    // ---------- Message removal ----------

    [Fact]
    public void Admin_removal_clears_the_message_once()
    {
        var a = Guid.NewGuid();
        var dm = Conversation.StartDirect(a, Guid.NewGuid(), Now).Value;
        var message = dm.Post(a, "spam spam", Now, [new UploadedFile("raw:freeqy/x.pdf", "x.pdf", "application/pdf", 10)]).Value;
        message.Attachments.ShouldHaveSingleItem();
        message.ClearDomainEvents();
        var later = Now.AddHours(2);

        message.Remove(later);

        message.Content.ShouldBeNull();
        message.DeletedAt.ShouldBe(later);
        message.IsDeleted.ShouldBeTrue();
        message.Attachments.ShouldBeEmpty();
        message.DomainEvents.ShouldHaveSingleItem().ShouldBe(new MessageDeleted(dm.Id, message.Id));

        message.Remove(later.AddHours(1));
        message.DeletedAt.ShouldBe(later);
        message.DomainEvents.Count.ShouldBe(1);
    }
}
