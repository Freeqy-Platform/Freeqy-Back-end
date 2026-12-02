using Freeqy.Domain.Common;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;

namespace Freeqy.Application.UnitTests.Projects;

public class ProjectDomainTests
{
    private static readonly DateTime Now = new(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc);
    private readonly Guid _owner = Guid.NewGuid();

    private static ProjectDetails Details(string name = "  Smart   Campus ", params Guid[] technologies) =>
        new(name, "Graduation project", ProjectVisibility.Public, Guid.NewGuid(), technologies);

    private Project NewProject() => Project.CreateForUser(Details(), _owner, Now);

    private ProjectActor Owner(Project project) => project.ActorFor(_owner, null);

    private Guid AddMember(Project project, ProjectRole role = ProjectRole.Member)
    {
        var member = Guid.NewGuid();
        var invitation = project.Invite(Owner(project), member, role, Now).Value;
        project.Accept(invitation.Id, member, Now).IsSuccess.ShouldBeTrue();
        return member;
    }

    private Team TeamManagedBy(Guid userId, TeamRole role = TeamRole.Owner)
    {
        var team = Team.Create($"Team {Guid.NewGuid():N}", null, TeamVisibility.Public, role == TeamRole.Owner ? userId : Guid.NewGuid(), Now);
        if (role != TeamRole.Owner)
        {
            var invitation = team.Invite(team.OwnerId, userId, role, Now).Value;
            team.Accept(invitation.Id, userId, Now).IsSuccess.ShouldBeTrue();
        }

        return team;
    }

    [Fact]
    public void Creator_is_owner_and_project_starts_in_planning()
    {
        var project = NewProject();

        project.Name.ShouldBe("Smart Campus");
        project.NormalizedName.ShouldBe("SMART CAMPUS");
        project.Status.ShouldBe(ProjectStatus.Planning);
        project.OwnerType.ShouldBe(ProjectOwnerType.User);
        project.OwnerUserId.ShouldBe(_owner);
        project.Members.ShouldHaveSingleItem().Role.ShouldBe(ProjectRole.Owner);
    }

    [Fact]
    public void Technologies_are_replaced_without_duplicates()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var project = Project.CreateForUser(Details("P", a, b, b), _owner, Now);
        project.Technologies.Select(t => t.TechnologyId).ShouldBe([a, b], ignoreOrder: true);

        project.Update(Owner(project), Details("P", b, c)).IsSuccess.ShouldBeTrue();
        project.Technologies.Select(t => t.TechnologyId).ShouldBe([b, c], ignoreOrder: true);
    }

    [Fact]
    public void Leads_manage_members_but_only_the_owner_hands_out_lead()
    {
        var project = NewProject();
        var lead = AddMember(project, ProjectRole.Lead);
        var member = AddMember(project);
        var leadActor = project.ActorFor(lead, null);

        project.Invite(leadActor, Guid.NewGuid(), ProjectRole.Member, Now).IsSuccess.ShouldBeTrue();
        project.Invite(leadActor, Guid.NewGuid(), ProjectRole.Lead, Now).Error.ShouldBe(ProjectErrors.NotAllowed);
        project.ChangeRole(leadActor, member, ProjectRole.Lead).Error.ShouldBe(ProjectErrors.NotAllowed);
        project.RemoveMember(leadActor, _owner).Error.ShouldBe(ProjectErrors.NotAllowed);
        project.RemoveMember(leadActor, member).IsSuccess.ShouldBeTrue();
        project.Delete(leadActor).Error.ShouldBe(ProjectErrors.NotAllowed);
    }

    [Fact]
    public void Members_cannot_edit_and_outsiders_have_no_role()
    {
        var project = NewProject();
        var member = AddMember(project);

        project.Update(project.ActorFor(member, null), Details()).Error.ShouldBe(ProjectErrors.NotAllowed);
        project.ChangeStatus(project.ActorFor(member, null), ProjectStatus.Active).Error.ShouldBe(ProjectErrors.NotAllowed);
        project.ActorFor(Guid.NewGuid(), null).Role.ShouldBeNull();
    }

    [Fact]
    public void Archived_projects_take_no_new_members()
    {
        var project = NewProject();
        var invitee = Guid.NewGuid();
        var invitation = project.Invite(Owner(project), invitee, ProjectRole.Member, Now).Value;

        project.ChangeStatus(Owner(project), ProjectStatus.Archived).IsSuccess.ShouldBeTrue();

        project.Accept(invitation.Id, invitee, Now).Error.ShouldBe(ProjectErrors.Archived);
        project.Invite(Owner(project), Guid.NewGuid(), ProjectRole.Member, Now).Error.ShouldBe(ProjectErrors.Archived);
    }

    [Fact]
    public void Invitations_expire_and_cannot_be_used_twice()
    {
        var project = NewProject();
        var invitee = Guid.NewGuid();
        var invitation = project.Invite(Owner(project), invitee, ProjectRole.Member, Now).Value;

        project.Invite(Owner(project), invitee, ProjectRole.Member, Now).Error.ShouldBe(ProjectErrors.AlreadyInvited);
        project.Accept(invitation.Id, invitee, Now + Project.InvitationLifetime).Error.ShouldBe(ProjectErrors.InvitationNotPending);
        project.Accept(invitation.Id, Guid.NewGuid(), Now).Error.ShouldBe(ProjectErrors.InvitationNotFound);
    }

    [Fact]
    public void Project_is_full_at_the_member_limit()
    {
        var project = NewProject();
        for (var i = 1; i < Project.MaxMembers; i++)
            AddMember(project);

        project.Invite(Owner(project), Guid.NewGuid(), ProjectRole.Member, Now).Error.ShouldBe(ProjectErrors.ProjectFull);
    }

    [Fact]
    public void The_owner_cannot_leave_but_members_can()
    {
        var project = NewProject();
        var member = AddMember(project);

        project.Leave(_owner).Error.ShouldBe(ProjectErrors.OwnerCannotLeave);
        project.Leave(member).IsSuccess.ShouldBeTrue();
        project.IsMember(member).ShouldBeFalse();
    }

    [Fact]
    public void Moving_to_a_managed_team_makes_the_owner_a_lead()
    {
        var project = NewProject();
        var team = TeamManagedBy(_owner, TeamRole.Admin);

        project.MoveToTeam(Owner(project), team).IsSuccess.ShouldBeTrue();

        project.OwnerType.ShouldBe(ProjectOwnerType.Team);
        project.OwnerTeamId.ShouldBe(team.Id);
        project.OwnerUserId.ShouldBeNull();
        project.MemberOf(_owner)!.Role.ShouldBe(ProjectRole.Lead);
        project.ActorFor(_owner, team).Role.ShouldBe(ProjectRole.Owner);
        project.DomainEvents.OfType<ProjectMovedToTeam>().ShouldHaveSingleItem().TeamId.ShouldBe(team.Id);
    }

    [Fact]
    public void Moving_needs_owner_or_admin_rights_in_the_team()
    {
        var project = NewProject();
        var team = TeamManagedBy(_owner, TeamRole.Member);

        project.MoveToTeam(Owner(project), team).Error.ShouldBe(ProjectErrors.NotTeamManager);
        project.OwnerType.ShouldBe(ProjectOwnerType.User);
    }

    [Fact]
    public void Only_the_owning_user_can_move_and_only_once()
    {
        var project = NewProject();
        var lead = AddMember(project, ProjectRole.Lead);
        var leadsTeam = TeamManagedBy(lead);
        var team = TeamManagedBy(_owner);

        project.MoveToTeam(project.ActorFor(lead, null), leadsTeam).Error.ShouldBe(ProjectErrors.NotAllowed);
        project.MoveToTeam(Owner(project), team).IsSuccess.ShouldBeTrue();
        project.MoveToTeam(project.ActorFor(_owner, team), team).Error.ShouldBe(ProjectErrors.AlreadyTeamOwned);
    }

    [Fact]
    public void Team_admins_act_as_owner_of_team_projects()
    {
        var creator = Guid.NewGuid();
        var team = TeamManagedBy(creator);
        var admin = Guid.NewGuid();
        var plainMember = Guid.NewGuid();
        team.Accept(team.Invite(creator, admin, TeamRole.Admin, Now).Value.Id, admin, Now);
        team.Accept(team.Invite(creator, plainMember, TeamRole.Member, Now).Value.Id, plainMember, Now);

        var project = Project.CreateForTeam(Details(), team, creator, Now).Value;

        project.MemberOf(creator)!.Role.ShouldBe(ProjectRole.Lead);
        project.ActorFor(admin, team).Role.ShouldBe(ProjectRole.Owner);
        project.ActorFor(plainMember, team).Role.ShouldBeNull();
        project.Delete(project.ActorFor(admin, team)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void Plain_team_members_cannot_create_team_projects()
    {
        var member = Guid.NewGuid();
        var team = TeamManagedBy(member, TeamRole.Member);

        Project.CreateForTeam(Details(), team, member, Now).Error.ShouldBe(ProjectErrors.NotTeamManager);
    }

    [Fact]
    public void Team_projects_need_their_team_to_resolve_access()
    {
        var team = TeamManagedBy(_owner);
        var project = Project.CreateForTeam(Details(), team, _owner, Now).Value;

        Should.Throw<InvalidOperationException>(() => project.ActorFor(_owner, null));
        Should.Throw<InvalidOperationException>(() => project.ActorFor(_owner, TeamManagedBy(_owner)));
    }

    [Fact]
    public void Private_projects_are_visible_only_to_people_with_a_role()
    {
        var project = Project.CreateForUser(Details() with { Visibility = ProjectVisibility.Private }, _owner, Now);

        project.IsVisibleTo(Owner(project)).ShouldBeTrue();
        project.IsVisibleTo(project.ActorFor(Guid.NewGuid(), null)).ShouldBeFalse();
    }

    [Fact]
    public void Accepting_raises_member_joined()
    {
        var project = NewProject();
        var member = AddMember(project);

        project.Invitations.ShouldHaveSingleItem().Status.ShouldBe(InvitationStatus.Accepted);
        project.DomainEvents.OfType<ProjectMemberJoined>().ShouldHaveSingleItem().UserId.ShouldBe(member);
    }
}
