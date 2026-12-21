using Freeqy.Domain.Openings;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Showcases;
using Freeqy.Domain.Teams;

namespace Freeqy.Application.UnitTests.Moderation;

/// <summary>Rules added after the Phase 3.3 review: admin-removed showcases and what a suspension blocks.</summary>
public class ModerationHardeningDomainTests
{
    private static readonly DateTime Now = new(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
    private readonly Guid _owner = Guid.NewGuid();

    private static ProjectDetails Details() =>
        new("Smart Campus", "Graduation project", ProjectVisibility.Public, Guid.NewGuid(), []);

    private Project NewProject() => Project.CreateForUser(Details(), _owner, Now);

    private ProjectActor Owner(Project project) => project.ActorFor(_owner, null);

    private Team NewTeam() => Team.Create("Code Crafters", null, TeamVisibility.Public, _owner, Now);

    private static ProjectShowcase ShowcaseWithSummary()
    {
        var showcase = ProjectShowcase.Create(Guid.NewGuid());
        showcase.Update(new ShowcaseDetails("A study planner", "Plans your week.", null, null, []));
        return showcase;
    }

    private static OpeningDetails OpeningDetails(string title = "Flutter Developer") =>
        new(title, "Build the mobile app", 2, [Guid.NewGuid()], null);

    // ---------- Showcase removed by an admin ----------

    [Fact]
    public void An_admin_removed_showcase_cannot_be_published_until_restored()
    {
        var showcase = ShowcaseWithSummary();
        showcase.Publish(Now).IsSuccess.ShouldBeTrue();

        showcase.RemoveByAdmin(Now.AddHours(1));
        (showcase.IsPublished, showcase.RemovedByAdminAt).ShouldBe((false, (DateTime?)Now.AddHours(1)));

        showcase.Publish(Now.AddHours(2)).Error.ShouldBe(ShowcaseErrors.RemovedByAdmin);
        showcase.IsPublished.ShouldBeFalse();

        showcase.Restore();
        showcase.RemovedByAdminAt.ShouldBeNull();
        // Restoring doesn't publish it again
        showcase.IsPublished.ShouldBeFalse();

        showcase.Publish(Now.AddHours(3)).IsSuccess.ShouldBeTrue();
        showcase.IsPublished.ShouldBeTrue();
    }

    [Fact]
    public void RemoveByAdmin_is_idempotent_and_keeps_the_first_time()
    {
        var showcase = ShowcaseWithSummary();

        showcase.RemoveByAdmin(Now);
        showcase.RemoveByAdmin(Now.AddDays(1));

        showcase.RemovedByAdminAt.ShouldBe(Now);
        showcase.IsPublished.ShouldBeFalse();
    }

    [Fact]
    public void Removed_by_admin_wins_over_a_missing_summary()
    {
        var showcase = ProjectShowcase.Create(Guid.NewGuid());
        showcase.RemoveByAdmin(Now);
        showcase.Publish(Now).Error.ShouldBe(ShowcaseErrors.RemovedByAdmin);

        showcase.Restore();
        showcase.Publish(Now).Error.ShouldBe(ShowcaseErrors.SummaryRequired);
    }

    // ---------- Suspended project ----------

    [Fact]
    public void A_suspended_project_cannot_invite_supervisors()
    {
        var project = NewProject();
        project.Suspend(Now);

        project.InviteSupervisor(Owner(project), "doctor@uni.test", "DOCTOR@UNI.TEST", Now).Error.ShouldBe(ProjectErrors.Suspended);
        project.SupervisorInvitations.ShouldBeEmpty();

        project.Unsuspend();
        project.InviteSupervisor(Owner(project), "doctor@uni.test", "DOCTOR@UNI.TEST", Now).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void A_pending_supervisor_invitation_cannot_be_accepted_while_suspended()
    {
        var project = NewProject();
        var invitation = project.InviteSupervisor(Owner(project), "doctor@uni.test", "DOCTOR@UNI.TEST", Now).Value;
        var supervisor = Guid.NewGuid();

        project.Suspend(Now);
        project.AcceptSupervisorInvitation(invitation.Id, project.ActorFor(supervisor, null), "DOCTOR@UNI.TEST", Now)
            .Error.ShouldBe(ProjectErrors.Suspended);
        project.IsSupervisor(supervisor).ShouldBeFalse();

        project.Unsuspend();
        project.AcceptSupervisorInvitation(invitation.Id, project.ActorFor(supervisor, null), "DOCTOR@UNI.TEST", Now).IsSuccess.ShouldBeTrue();
        project.IsSupervisor(supervisor).ShouldBeTrue();
    }

    [Fact]
    public void A_suspended_project_cannot_be_deleted()
    {
        var project = NewProject();
        project.ClearDomainEvents();
        project.Suspend(Now);

        project.Delete(Owner(project)).Error.ShouldBe(ProjectErrors.Suspended);
        project.DomainEvents.OfType<ProjectDeleted>().ShouldBeEmpty();

        project.Unsuspend();
        project.Delete(Owner(project)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void A_non_owner_still_gets_not_allowed_when_deleting_a_suspended_project()
    {
        var project = NewProject();
        project.Suspend(Now);
        project.Delete(project.ActorFor(Guid.NewGuid(), null)).Error.ShouldBe(ProjectErrors.NotAllowed);
    }

    // ---------- Suspended team ----------

    [Fact]
    public void A_project_cannot_be_created_for_a_suspended_team()
    {
        var team = NewTeam();
        team.Suspend(Now);

        Project.CreateForTeam(Details(), team, _owner, Now).Error.ShouldBe(TeamErrors.Suspended);

        team.Unsuspend();
        Project.CreateForTeam(Details(), team, _owner, Now).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void Creating_for_a_suspended_team_by_a_non_manager_is_still_not_allowed()
    {
        var team = NewTeam();
        team.Suspend(Now);
        Project.CreateForTeam(Details(), team, Guid.NewGuid(), Now).Error.ShouldBe(ProjectErrors.NotTeamManager);
    }

    [Fact]
    public void A_suspended_project_cannot_move_to_a_team()
    {
        var project = NewProject();
        var team = NewTeam();
        project.Suspend(Now);

        project.MoveToTeam(Owner(project), team).Error.ShouldBe(ProjectErrors.Suspended);
        (project.OwnerType, project.OwnerTeamId).ShouldBe((ProjectOwnerType.User, (Guid?)null));
    }

    [Fact]
    public void A_project_cannot_move_into_a_suspended_team()
    {
        var project = NewProject();
        var team = NewTeam();
        team.Suspend(Now);

        project.MoveToTeam(Owner(project), team).Error.ShouldBe(TeamErrors.Suspended);
        project.OwnerType.ShouldBe(ProjectOwnerType.User);

        team.Unsuspend();
        project.MoveToTeam(Owner(project), team).IsSuccess.ShouldBeTrue();
        (project.OwnerType, project.OwnerTeamId).ShouldBe((ProjectOwnerType.Team, (Guid?)team.Id));
    }

    [Fact]
    public void A_pending_team_invitation_made_before_the_suspension_cannot_be_accepted()
    {
        var team = NewTeam();
        var invitee = Guid.NewGuid();
        var invitation = team.Invite(_owner, invitee, TeamRole.Member, Now).Value;

        team.Suspend(Now.AddHours(1));

        team.Accept(invitation.Id, invitee, Now.AddHours(2)).Error.ShouldBe(TeamErrors.Suspended);
        team.IsMember(invitee).ShouldBeFalse();
    }

    // ---------- Openings ----------

    [Fact]
    public void An_opening_of_a_suspended_project_cannot_be_edited()
    {
        var project = NewProject();
        var opening = Opening.ForProject(project.Id, OpeningScope.ForProject(project, null), _owner, OpeningDetails(), Now).Value;

        project.Suspend(Now);
        opening.Update(OpeningScope.ForProject(project, null), _owner, OpeningDetails("Edited"), Now).Error.ShouldBe(ProjectErrors.Suspended);
        opening.Title.ShouldBe("Flutter Developer");

        project.Unsuspend();
        opening.Update(OpeningScope.ForProject(project, null), _owner, OpeningDetails("Edited"), Now).IsSuccess.ShouldBeTrue();
        opening.Title.ShouldBe("Edited");
    }

    [Fact]
    public void An_opening_of_an_archived_project_can_still_be_edited()
    {
        var project = NewProject();
        var opening = Opening.ForProject(project.Id, OpeningScope.ForProject(project, null), _owner, OpeningDetails(), Now).Value;

        project.ChangeStatus(Owner(project), ProjectStatus.Archived).IsSuccess.ShouldBeTrue();
        OpeningScope.ForProject(project, null).HostBlocker.ShouldBe(ProjectErrors.Archived);

        opening.Update(OpeningScope.ForProject(project, null), _owner, OpeningDetails("Edited"), Now).IsSuccess.ShouldBeTrue();
        opening.Title.ShouldBe("Edited");
    }

    [Fact]
    public void An_opening_of_a_suspended_team_cannot_be_edited()
    {
        var team = NewTeam();
        var opening = Opening.ForTeam(team.Id, OpeningScope.ForTeam(team), _owner, OpeningDetails(), Now).Value;

        team.Suspend(Now);
        opening.Update(OpeningScope.ForTeam(team), _owner, OpeningDetails("Edited"), Now).Error.ShouldBe(TeamErrors.Suspended);
        opening.Title.ShouldBe("Flutter Developer");
    }
}
