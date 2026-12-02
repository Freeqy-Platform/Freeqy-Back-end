using Freeqy.Domain.Openings;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;

namespace Freeqy.Application.UnitTests.Openings;

public class OpeningDomainTests
{
    private static readonly DateTime Now = new(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc);
    private readonly Guid _owner = Guid.NewGuid();

    private static OpeningDetails Details(int seats = 2, DateTime? closesAt = null, Guid[]? skills = null) =>
        new("  Flutter   Developer ", " Mobile app ", seats, skills ?? [Guid.NewGuid()], closesAt);

    private Project NewProject() =>
        Project.CreateForUser(new ProjectDetails("Smart Campus", null, ProjectVisibility.Public, Guid.NewGuid(), []), _owner, Now);

    private Guid AddMember(Project project, ProjectRole role = ProjectRole.Member)
    {
        var member = Guid.NewGuid();
        var invitation = project.Invite(project.ActorFor(_owner, null), member, role, Now).Value;
        project.Accept(invitation.Id, member, Now).IsSuccess.ShouldBeTrue();
        return member;
    }

    private Opening Create(Project project, int seats = 2, DateTime? closesAt = null) =>
        Opening.ForProject(project.Id, OpeningScope.ForProject(project, null), _owner, Details(seats, closesAt), Now).Value;

    // ---------- Create / update ----------

    [Fact]
    public void Lead_creates_an_opening_with_cleaned_details()
    {
        var project = NewProject();
        var lead = AddMember(project, ProjectRole.Lead);

        var opening = Opening.ForProject(project.Id, OpeningScope.ForProject(project, null), lead, Details(), Now).Value;

        opening.ProjectId.ShouldBe(project.Id);
        opening.TeamId.ShouldBeNull();
        opening.Title.ShouldBe("Flutter Developer");
        opening.Description.ShouldBe("Mobile app");
        opening.Status.ShouldBe(OpeningStatus.Open);
        opening.CreatedById.ShouldBe(lead);
        opening.Skills.ShouldHaveSingleItem();
    }

    [Fact]
    public void Plain_members_and_archived_projects_cannot_create()
    {
        var project = NewProject();
        var member = AddMember(project);

        Opening.ForProject(project.Id, OpeningScope.ForProject(project, null), member, Details(), Now).Error.ShouldBe(OpeningErrors.NotAllowed);
        Opening.ForProject(project.Id, OpeningScope.ForProject(project, null), _owner, Details(closesAt: Now), Now).Error
            .ShouldBe(OpeningErrors.ClosesInPast);

        project.ChangeStatus(project.ActorFor(_owner, null), ProjectStatus.Archived);
        Opening.ForProject(project.Id, OpeningScope.ForProject(project, null), _owner, Details(), Now).Error.ShouldBe(ProjectErrors.Archived);
    }

    [Fact]
    public void Team_owner_and_admins_manage_team_openings_and_members_do_not()
    {
        var teamOwner = Guid.NewGuid();
        var team = Team.Create("Team", null, TeamVisibility.Public, teamOwner, Now);
        var member = Guid.NewGuid();
        team.Accept(team.Invite(teamOwner, member, TeamRole.Member, Now).Value.Id, member, Now);

        Opening.ForTeam(team.Id, OpeningScope.ForTeam(team), member, Details(), Now).Error.ShouldBe(OpeningErrors.NotAllowed);
        var opening = Opening.ForTeam(team.Id, OpeningScope.ForTeam(team), teamOwner, Details(), Now).Value;
        opening.TeamId.ShouldBe(team.Id);
        opening.Apply(OpeningScope.ForTeam(team), member, null, Now).Error.ShouldBe(OpeningErrors.AlreadyMember);
    }

    [Fact]
    public void Seats_cannot_drop_below_filled_and_raising_them_reopens_a_filled_opening()
    {
        var project = NewProject();
        var scope = OpeningScope.ForProject(project, null);
        var opening = Create(project, seats: 1);
        var request = opening.Apply(scope, Guid.NewGuid(), null, Now).Value;
        opening.Accept(scope, _owner, request.Id, Now).IsSuccess.ShouldBeTrue();
        opening.Status.ShouldBe(OpeningStatus.Filled);

        opening.Update(scope, _owner, Details(seats: 0), Now).Error.Code.ShouldBe("Opening.SeatsBelowFilled");
        opening.Update(scope, _owner, Details(seats: 3), Now).IsSuccess.ShouldBeTrue();
        opening.Status.ShouldBe(OpeningStatus.Open);
        opening.Skills.ShouldHaveSingleItem();
    }

    // ---------- Apply / withdraw ----------

    [Fact]
    public void Applying_raises_an_event_and_only_one_pending_request_is_allowed()
    {
        var project = NewProject();
        var scope = OpeningScope.ForProject(project, null);
        var opening = Create(project);
        var applicant = Guid.NewGuid();

        var request = opening.Apply(scope, applicant, "  I know Dart ", Now).Value;

        request.Message.ShouldBe("I know Dart");
        request.Status.ShouldBe(JoinRequestStatus.Pending);
        opening.DomainEvents.OfType<JoinRequestCreated>().ShouldHaveSingleItem()
            .ShouldBe(new JoinRequestCreated(opening.Id, request.Id, applicant));
        opening.Apply(scope, applicant, null, Now).Error.ShouldBe(OpeningErrors.AlreadyApplied);

        // After withdrawing (or a rejection) they may apply again
        opening.Withdraw(request.Id, applicant, Now).IsSuccess.ShouldBeTrue();
        opening.Withdraw(request.Id, applicant, Now).Error.ShouldBe(OpeningErrors.RequestNotPending);
        var again = opening.Apply(scope, applicant, null, Now).Value;
        opening.Reject(scope, _owner, again.Id, " Not now ", Now).IsSuccess.ShouldBeTrue();
        again.RejectionReason.ShouldBe("Not now");
        opening.Apply(scope, applicant, null, Now).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void Members_owning_team_managers_and_late_applicants_cannot_apply()
    {
        var teamOwner = Guid.NewGuid();
        var team = Team.Create("Team", null, TeamVisibility.Public, teamOwner, Now);
        var project = Project.CreateForTeam(
            new ProjectDetails("Team project", null, ProjectVisibility.Public, Guid.NewGuid(), []), team, teamOwner, Now).Value;
        var scope = OpeningScope.ForProject(project, team);
        var opening = Opening.ForProject(project.Id, scope, teamOwner, Details(closesAt: Now.AddDays(1)), Now).Value;

        // The team owner acts as project Owner without a membership row
        opening.Apply(scope, teamOwner, null, Now).Error.ShouldBe(OpeningErrors.AlreadyMember);
        opening.Apply(scope, Guid.NewGuid(), null, Now.AddDays(2)).Error.ShouldBe(OpeningErrors.NotOpen);
    }

    [Fact]
    public void A_full_project_blocks_applications()
    {
        var project = NewProject();
        while (project.Members.Count < Project.MaxMembers)
            AddMember(project);
        var opening = Create(project);

        opening.Apply(OpeningScope.ForProject(project, null), Guid.NewGuid(), null, Now).Error.ShouldBe(ProjectErrors.ProjectFull);
    }

    // ---------- Accept / reject / close ----------

    [Fact]
    public void Accepting_the_last_seat_fills_the_opening_and_rejects_the_other_pending_requests()
    {
        var project = NewProject();
        var scope = OpeningScope.ForProject(project, null);
        var opening = Create(project, seats: 1);
        var first = opening.Apply(scope, Guid.NewGuid(), null, Now).Value;
        var second = opening.Apply(scope, Guid.NewGuid(), null, Now).Value;
        opening.ClearDomainEvents();

        opening.Accept(scope, _owner, first.Id, Now).IsSuccess.ShouldBeTrue();

        first.Status.ShouldBe(JoinRequestStatus.Accepted);
        first.RespondedById.ShouldBe(_owner);
        opening.FilledSeats.ShouldBe(1);
        opening.Status.ShouldBe(OpeningStatus.Filled);
        second.Status.ShouldBe(JoinRequestStatus.Rejected);
        opening.DomainEvents.OfType<JoinRequestRejected>().ShouldHaveSingleItem()
            .ShouldBe(new JoinRequestRejected(opening.Id, second.Id, second.ApplicantId, null, Opening.FilledReason));
        opening.Accept(scope, _owner, second.Id, Now).Error.ShouldBe(OpeningErrors.RequestNotPending);
    }

    [Fact]
    public void Only_managers_answer_requests()
    {
        var project = NewProject();
        var member = AddMember(project);
        var scope = OpeningScope.ForProject(project, null);
        var opening = Create(project);
        var request = opening.Apply(scope, Guid.NewGuid(), null, Now).Value;

        opening.Accept(scope, member, request.Id, Now).Error.ShouldBe(OpeningErrors.NotAllowed);
        opening.Reject(scope, member, request.Id, null, Now).Error.ShouldBe(OpeningErrors.NotAllowed);
        opening.Accept(scope, _owner, Guid.NewGuid(), Now).Error.ShouldBe(OpeningErrors.RequestNotFound);
    }

    [Fact]
    public void Closing_rejects_pending_requests_and_reopening_needs_a_future_closing_date()
    {
        var project = NewProject();
        var scope = OpeningScope.ForProject(project, null);
        var opening = Create(project, closesAt: Now.AddDays(1));
        var request = opening.Apply(scope, Guid.NewGuid(), null, Now).Value;

        opening.Close(scope, _owner, Now).IsSuccess.ShouldBeTrue();
        opening.Status.ShouldBe(OpeningStatus.Closed);
        request.Status.ShouldBe(JoinRequestStatus.Rejected);
        request.RejectionReason.ShouldBe(Opening.ClosedReason);
        opening.Close(scope, _owner, Now).Error.ShouldBe(OpeningErrors.AlreadyClosed);

        opening.Reopen(scope, _owner, Now.AddDays(2)).Error.ShouldBe(OpeningErrors.Expired);
        opening.Reopen(scope, _owner, Now).IsSuccess.ShouldBeTrue();
        opening.Status.ShouldBe(OpeningStatus.Open);
        opening.Reopen(scope, _owner, Now).Error.ShouldBe(OpeningErrors.NotClosed);
    }

    [Fact]
    public void A_deleted_host_closes_the_opening_with_its_reason()
    {
        var project = NewProject();
        var opening = Create(project);
        var request = opening.Apply(OpeningScope.ForProject(project, null), Guid.NewGuid(), null, Now).Value;

        opening.CloseForDeletedHost("The project was deleted.", Now);

        opening.Status.ShouldBe(OpeningStatus.Closed);
        opening.DomainEvents.OfType<JoinRequestRejected>().ShouldHaveSingleItem().Reason.ShouldBe("The project was deleted.");
        request.RespondedById.ShouldBeNull();
    }

    // ---------- Joining the host ----------

    [Fact]
    public void Project_join_by_request_adds_a_member_and_names_the_request()
    {
        var project = NewProject();
        var lead = AddMember(project, ProjectRole.Lead);
        var applicant = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        project.ClearDomainEvents();

        project.AddMemberFromRequest(project.ActorFor(AddMember(project), null), applicant, requestId, Now).Error
            .ShouldBe(ProjectErrors.NotAllowed);
        project.AddMemberFromRequest(project.ActorFor(lead, null), applicant, requestId, Now).IsSuccess.ShouldBeTrue();

        project.MemberOf(applicant)!.Role.ShouldBe(ProjectRole.Member);
        project.DomainEvents.OfType<ProjectMemberJoined>().Last()
            .ShouldBe(new ProjectMemberJoined(project.Id, applicant, lead, JoinRequestId: requestId));
        project.AddMemberFromRequest(project.ActorFor(lead, null), applicant, requestId, Now).Error.ShouldBe(ProjectErrors.AlreadyMember);
    }

    [Fact]
    public void Team_join_by_request_adds_a_member_and_names_the_request()
    {
        var teamOwner = Guid.NewGuid();
        var team = Team.Create("Team", null, TeamVisibility.Public, teamOwner, Now);
        var applicant = Guid.NewGuid();
        var requestId = Guid.NewGuid();

        team.AddMemberFromRequest(Guid.NewGuid(), applicant, requestId, Now).Error.ShouldBe(TeamErrors.NotAllowed);
        team.AddMemberFromRequest(teamOwner, applicant, requestId, Now).IsSuccess.ShouldBeTrue();

        team.MemberOf(applicant)!.Role.ShouldBe(TeamRole.Member);
        team.DomainEvents.OfType<TeamMemberJoined>().ShouldHaveSingleItem()
            .ShouldBe(new TeamMemberJoined(team.Id, applicant, teamOwner, JoinRequestId: requestId));
    }
}
