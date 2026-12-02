using System.Net;
using Freeqy.Api.IntegrationTests.Infrastructure;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Projects;
using Freeqy.Domain.Projects;

namespace Freeqy.Api.IntegrationTests.Projects;

[Collection(ApiCollection.Name)]
public sealed class ProjectsEndpointsTests(FreeqyApiFactory factory)
{
    private sealed record IdResponse(Guid Id);

    private static string Unique(string prefix) => $"{prefix} {Guid.NewGuid().ToString("N")[..8]}";

    private async Task<Guid> CatalogItem(string list)
    {
        var admin = await factory.CreateAdminClientAsync();
        return (await (await admin.PostJsonAsync($"/api/v1/catalog/{list}", new { name = Unique(list) })).ReadAsync<IdResponse>()).Id;
    }

    private async Task<Guid> CreateProject(TestAccount owner, string? name = null, string visibility = "Public", Guid? teamId = null)
    {
        var body = new
        {
            name = name ?? Unique("Project"),
            description = "Graduation project",
            visibility,
            categoryId = await CatalogItem("categories"),
            technologyIds = new[] { await CatalogItem("technologies") },
            teamId
        };
        var response = await owner.Client.PostJsonAsync("/api/v1/projects", body);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.ReadAsync<IdResponse>()).Id;
    }

    private static async Task<Guid> CreateTeam(TestAccount owner) =>
        (await (await owner.Client.PostJsonAsync("/api/v1/teams", new { name = Unique("Team"), visibility = "Public" }))
            .ReadAsync<IdResponse>()).Id;

    private static async Task JoinTeam(TestAccount owner, Guid teamId, TestAccount user, string role)
    {
        var invitationId = (await (await owner.Client.PostJsonAsync($"/api/v1/teams/{teamId}/invitations", new { userId = user.Id, role }))
            .ReadAsync<IdResponse>()).Id;
        (await user.Client.PostAsync($"/api/v1/teams/invitations/{invitationId}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private static async Task JoinProject(TestAccount owner, Guid projectId, TestAccount user, string role = "Member")
    {
        var invitationId = (await (await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/invitations", new { userId = user.Id, role }))
            .ReadAsync<IdResponse>()).Id;
        (await user.Client.PostAsync($"/api/v1/projects/invitations/{invitationId}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Create_invite_accept_and_see_the_project()
    {
        var owner = await factory.CreateUserAsync();
        var mona = await factory.CreateUserAsync("Mona", "Ali");
        var name = Unique("Smart Campus");
        var projectId = await CreateProject(owner, name);

        (await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/invitations", new { userId = mona.Id }))
            .StatusCode.ShouldBe(HttpStatusCode.Created);

        var pending = await (await owner.Client.GetAsync($"/api/v1/projects/{projectId}/invitations")).ReadAsync<List<ProjectInvitationResponse>>();
        pending.ShouldHaveSingleItem().InviteeUserName.ShouldBe(mona.UserName);

        var invitation = (await (await mona.Client.GetAsync("/api/v1/projects/invitations/mine")).ReadAsync<List<ProjectInvitationResponse>>())
            .ShouldHaveSingleItem();
        invitation.ProjectName.ShouldBe(name);

        (await mona.Client.PostAsync($"/api/v1/projects/invitations/{invitation.Id}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await mona.Client.PostAsync($"/api/v1/projects/invitations/{invitation.Id}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var project = await (await mona.Client.GetAsync($"/api/v1/projects/{projectId}")).ReadAsync<ProjectDetailsResponse>();
        project.MyRole.ShouldBe(ProjectRole.Member);
        project.Status.ShouldBe(ProjectStatus.Planning);
        project.Owner.ShouldBe(new ProjectOwnerResponse(ProjectOwnerType.User, owner.Id, owner.UserName));
        project.Technologies.ShouldHaveSingleItem();
        project.Members.Select(m => (m.UserName, m.Role)).ShouldBe([(owner.UserName, ProjectRole.Owner), (mona.UserName, ProjectRole.Member)]);

        var search = await (await factory.CreateClient().GetAsync($"/api/v1/projects?search={Uri.EscapeDataString(name)}"))
            .ReadAsync<PagedResponse<ProjectSummaryResponse>>();
        var summary = search.Items.ShouldHaveSingleItem();
        summary.MemberCount.ShouldBe(2);
        summary.MyRole.ShouldBeNull();

        var mine = await (await mona.Client.GetAsync("/api/v1/projects?mine=true")).ReadAsync<PagedResponse<ProjectSummaryResponse>>();
        mine.Items.ShouldHaveSingleItem().Id.ShouldBe(projectId);
    }

    [Fact]
    public async Task Leads_edit_and_change_status()
    {
        var owner = await factory.CreateUserAsync();
        var lead = await factory.CreateUserAsync();
        var projectId = await CreateProject(owner);
        await JoinProject(owner, projectId, lead, "Lead");

        var update = new { name = "Renamed", visibility = "Private", categoryId = await CatalogItem("categories"), technologyIds = Array.Empty<Guid>() };
        (await lead.Client.PutJsonAsync($"/api/v1/projects/{projectId}", update)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await lead.Client.PutJsonAsync($"/api/v1/projects/{projectId}/status", new { status = "Active" })).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var project = await (await owner.Client.GetAsync($"/api/v1/projects/{projectId}")).ReadAsync<ProjectDetailsResponse>();
        project.Name.ShouldBe("Renamed");
        project.Status.ShouldBe(ProjectStatus.Active);
        project.Technologies.ShouldBeEmpty();
    }

    [Fact]
    public async Task Project_endpoints_require_sign_in()
    {
        var anonymous = factory.CreateClient();

        (await anonymous.PostJsonAsync("/api/v1/projects", new { name = "x", visibility = "Public", categoryId = Guid.NewGuid() }))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync("/api/v1/projects/invitations/mine")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.PostJsonAsync($"/api/v1/projects/{Guid.NewGuid()}/move-to-team", new { teamId = Guid.NewGuid() }))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Members_cannot_manage_the_project()
    {
        var owner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var outsider = await factory.CreateUserAsync();
        var projectId = await CreateProject(owner);
        await JoinProject(owner, projectId, member);

        var update = new { name = "Hijacked", visibility = "Public", categoryId = Guid.NewGuid() };
        (await member.Client.PutJsonAsync($"/api/v1/projects/{projectId}", update)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await member.Client.PutJsonAsync($"/api/v1/projects/{projectId}/status", new { status = "Archived" })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await member.Client.PostJsonAsync($"/api/v1/projects/{projectId}/invitations", new { userId = outsider.Id })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await member.Client.DeleteAsync($"/api/v1/projects/{projectId}/members/{owner.Id}")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await member.Client.DeleteAsync($"/api/v1/projects/{projectId}")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await outsider.Client.GetAsync($"/api/v1/projects/{projectId}/invitations")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Private_projects_look_missing_to_outsiders()
    {
        var owner = await factory.CreateUserAsync();
        var outsider = await factory.CreateUserAsync();
        var name = Unique("Hidden");
        var projectId = await CreateProject(owner, name, visibility: "Private");

        (await factory.CreateClient().GetAsync($"/api/v1/projects/{projectId}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await outsider.Client.GetAsync($"/api/v1/projects/{projectId}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await outsider.Client.DeleteAsync($"/api/v1/projects/{projectId}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var search = await (await outsider.Client.GetAsync($"/api/v1/projects?search={Uri.EscapeDataString(name)}"))
            .ReadAsync<PagedResponse<ProjectSummaryResponse>>();
        search.Items.ShouldBeEmpty();

        var ownSearch = await (await owner.Client.GetAsync($"/api/v1/projects?search={Uri.EscapeDataString(name)}"))
            .ReadAsync<PagedResponse<ProjectSummaryResponse>>();
        ownSearch.Items.ShouldHaveSingleItem().MyRole.ShouldBe(ProjectRole.Owner);
    }

    [Fact]
    public async Task Unknown_project_and_invitation_are_not_found()
    {
        var user = await factory.CreateUserAsync();

        (await user.Client.GetAsync($"/api/v1/projects/{Guid.NewGuid()}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await user.Client.PutJsonAsync($"/api/v1/projects/{Guid.NewGuid()}/status", new { status = "Active" })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await user.Client.PostAsync($"/api/v1/projects/invitations/{Guid.NewGuid()}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Deleted_projects_are_gone()
    {
        var owner = await factory.CreateUserAsync();
        var projectId = await CreateProject(owner);

        (await owner.Client.DeleteAsync($"/api/v1/projects/{projectId}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await owner.Client.GetAsync($"/api/v1/projects/{projectId}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Inactive_or_unknown_catalog_items_are_rejected()
    {
        var owner = await factory.CreateUserAsync();
        var body = new { name = Unique("P"), visibility = "Public", categoryId = Guid.NewGuid() };

        var response = await owner.Client.PostJsonAsync("/api/v1/projects", body);
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.ErrorCodeAsync()).ShouldBe(ProjectErrors.CategoryNotFound.Code);
    }

    [Fact]
    public async Task Owner_moves_project_to_a_team_they_manage()
    {
        var owner = await factory.CreateUserAsync();
        var teamOwner = await factory.CreateUserAsync();
        var teamId = await CreateTeam(teamOwner);
        await JoinTeam(teamOwner, teamId, owner, "Admin");
        var projectId = await CreateProject(owner);

        (await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/move-to-team", new { teamId })).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var project = await (await teamOwner.Client.GetAsync($"/api/v1/projects/{projectId}")).ReadAsync<ProjectDetailsResponse>();
        project.Owner.Type.ShouldBe(ProjectOwnerType.Team);
        project.Owner.Id.ShouldBe(teamId);
        project.MyRole.ShouldBe(ProjectRole.Owner); // team owner manages it without being a project member
        project.Members.ShouldHaveSingleItem().Role.ShouldBe(ProjectRole.Lead);

        var teamProjects = await (await teamOwner.Client.GetAsync($"/api/v1/projects?teamId={teamId}&mine=true"))
            .ReadAsync<PagedResponse<ProjectSummaryResponse>>();
        teamProjects.Items.ShouldHaveSingleItem().Id.ShouldBe(projectId);
    }

    [Fact]
    public async Task Moving_needs_owner_or_admin_rights_in_the_team()
    {
        var owner = await factory.CreateUserAsync();
        var teamOwner = await factory.CreateUserAsync();
        var lead = await factory.CreateUserAsync();
        var teamId = await CreateTeam(teamOwner);
        await JoinTeam(teamOwner, teamId, owner, "Member");
        var projectId = await CreateProject(owner);
        await JoinProject(owner, projectId, lead, "Lead");

        var asTeamMember = await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/move-to-team", new { teamId });
        asTeamMember.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await asTeamMember.ErrorCodeAsync()).ShouldBe(ProjectErrors.NotTeamManager.Code);

        (await lead.Client.PostJsonAsync($"/api/v1/projects/{projectId}/move-to-team", new { teamId })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/move-to-team", new { teamId = Guid.NewGuid() }))
            .StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Team_with_projects_cannot_be_deleted()
    {
        var teamOwner = await factory.CreateUserAsync();
        var teamId = await CreateTeam(teamOwner);
        var projectId = await CreateProject(teamOwner, teamId: teamId);

        var blocked = await teamOwner.Client.DeleteAsync($"/api/v1/teams/{teamId}");
        blocked.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await blocked.ErrorCodeAsync()).ShouldBe("Team.HasProjects");

        (await teamOwner.Client.DeleteAsync($"/api/v1/projects/{projectId}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await teamOwner.Client.DeleteAsync($"/api/v1/teams/{teamId}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Plain_team_members_cannot_create_team_projects()
    {
        var teamOwner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var teamId = await CreateTeam(teamOwner);
        await JoinTeam(teamOwner, teamId, member, "Member");

        var body = new { name = Unique("P"), visibility = "Public", categoryId = await CatalogItem("categories"), teamId };
        (await member.Client.PostJsonAsync("/api/v1/projects", body)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Archived_projects_refuse_invitations()
    {
        var owner = await factory.CreateUserAsync();
        var invitee = await factory.CreateUserAsync();
        var projectId = await CreateProject(owner);

        (await owner.Client.PutJsonAsync($"/api/v1/projects/{projectId}/status", new { status = "Archived" })).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var invite = await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/invitations", new { userId = invitee.Id });
        invite.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await invite.ErrorCodeAsync()).ShouldBe(ProjectErrors.Archived.Code);
    }
}
