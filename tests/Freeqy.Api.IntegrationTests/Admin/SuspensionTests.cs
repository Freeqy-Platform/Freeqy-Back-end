using System.Net;
using Freeqy.Api.IntegrationTests.Endorsements;
using Freeqy.Api.IntegrationTests.Infrastructure;
using Freeqy.Api.IntegrationTests.Messaging;
using Freeqy.Api.IntegrationTests.Notifications;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Projects;
using Freeqy.Application.Features.Teams;
using Freeqy.Domain.Notifications;

namespace Freeqy.Api.IntegrationTests.Admin;

/// <summary>Projects and teams suspended by resolving a report with RemoveContent, and lifted by an admin.</summary>
[Collection(ApiCollection.Name)]
public sealed class SuspensionTests(FreeqyApiFactory factory)
{
    [Fact]
    public async Task A_suspended_project_is_hidden_from_outsiders_and_read_only_for_members_until_unsuspended()
    {
        var admin = await factory.CreateAdminClientAsync();
        var owner = await factory.CreateUserAsync("Omar", "Owner");
        var member = await factory.CreateUserAsync("Mona", "Member");
        var outsider = await factory.CreateUserAsync("Otto", "Outsider");
        var categoryId = await Phase3Scenario.CreateCatalogItem(factory, "categories");
        var projectId = await Phase3Scenario.CreateProject(factory, owner, status: "Active", join: member);
        var name = (await Project(owner, projectId)).Name;

        var reportId = await AdminScenario.Report(outsider, "Project", projectId, "Scam");
        await AdminScenario.ResolveOk(admin, reportId, "RemoveContent");

        // Outsiders and anonymous callers: gone
        (await outsider.Client.GetAsync($"/api/v1/projects/{projectId}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await factory.CreateClient().GetAsync($"/api/v1/projects/{projectId}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await ListedProjects(name)).ShouldNotContain(p => p.Id == projectId);

        // Members: read only
        var seen = await Project(member, projectId);
        seen.IsSuspended.ShouldBeTrue();
        (await Project(owner, projectId)).IsSuspended.ShouldBeTrue();

        var edit = await owner.Client.PutJsonAsync($"/api/v1/projects/{projectId}", EditBody(name, categoryId));
        edit.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await edit.ErrorCodeAsync()).ShouldBe("Project.Suspended");

        var task = await member.Client.PostJsonAsync($"/api/v1/projects/{projectId}/tasks", new { title = "New task" });
        task.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await task.ErrorCodeAsync()).ShouldBe("Task.BoardReadOnly");

        (await NotificationsScenario.List(owner)).Items.ShouldContain(n => n.Type == NotificationType.ContentRemoved && n.ReportId == reportId);
        (await AdminScenario.Details(admin, reportId)).Target.IsSuspended.ShouldBe(true);
        (await AdminScenario.Stats(admin)).Projects.Suspended.ShouldBeGreaterThan(0);

        // Unsuspend restores everything (twice is fine)
        (await admin.PostAsync($"/api/v1/admin/projects/{projectId}/unsuspend", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await admin.PostAsync($"/api/v1/admin/projects/{projectId}/unsuspend", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await outsider.Client.GetAsync($"/api/v1/projects/{projectId}")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await ListedProjects(name)).ShouldContain(p => p.Id == projectId);
        (await Project(member, projectId)).IsSuspended.ShouldBeFalse();
        (await owner.Client.PutJsonAsync($"/api/v1/projects/{projectId}", EditBody(name, categoryId))).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await member.Client.PostJsonAsync($"/api/v1/projects/{projectId}/tasks", new { title = "New task" })).StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    [Fact]
    public async Task A_suspended_team_is_hidden_from_outsiders_and_read_only_until_unsuspended()
    {
        var admin = await factory.CreateAdminClientAsync();
        var owner = await factory.CreateUserAsync("Omar", "Owner");
        var outsider = await factory.CreateUserAsync("Otto", "Outsider");
        var invitee = await factory.CreateUserAsync("Ivy", "Invitee");
        var teamId = await MessagingScenario.CreateTeam(owner);
        var team = await (await owner.Client.GetAsync($"/api/v1/teams/{teamId}")).ReadAsync<TeamDetailsResponse>();

        var reportId = await AdminScenario.Report(outsider, "Team", teamId, "Inappropriate");
        await AdminScenario.ResolveOk(admin, reportId, "RemoveContent");

        (await outsider.Client.GetAsync($"/api/v1/teams/{teamId}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await factory.CreateClient().GetAsync($"/api/v1/teams/{teamId}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await ListedTeams(team.Name)).ShouldNotContain(t => t.Id == teamId);

        var seen = await (await owner.Client.GetAsync($"/api/v1/teams/{teamId}")).ReadAsync<TeamDetailsResponse>();
        seen.IsSuspended.ShouldBeTrue();

        var edit = await owner.Client.PutJsonAsync($"/api/v1/teams/{teamId}", new { name = team.Name, description = "Edited", visibility = "Public" });
        edit.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await edit.ErrorCodeAsync()).ShouldBe("Team.Suspended");
        var invite = await owner.Client.PostJsonAsync($"/api/v1/teams/{teamId}/invitations", new { userId = invitee.Id, role = "Member" });
        invite.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        (await NotificationsScenario.List(owner)).Items.ShouldContain(n => n.Type == NotificationType.ContentRemoved && n.ReportId == reportId);

        (await admin.PostAsync($"/api/v1/admin/teams/{teamId}/unsuspend", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await outsider.Client.GetAsync($"/api/v1/teams/{teamId}")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await ListedTeams(team.Name)).ShouldContain(t => t.Id == teamId);
        (await owner.Client.PutJsonAsync($"/api/v1/teams/{teamId}", new { name = team.Name, description = "Edited", visibility = "Public" }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Unsuspending_unknown_or_deleted_items_is_404()
    {
        var admin = await factory.CreateAdminClientAsync();
        (await admin.PostAsync($"/api/v1/admin/projects/{Guid.NewGuid()}/unsuspend", null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await admin.PostAsync($"/api/v1/admin/teams/{Guid.NewGuid()}/unsuspend", null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var owner = await factory.CreateUserAsync();
        var projectId = await new MessagingScenario(factory).CreateProject(owner);
        (await owner.Client.DeleteAsync($"/api/v1/projects/{projectId}")).IsSuccessStatusCode.ShouldBeTrue();
        (await admin.PostAsync($"/api/v1/admin/projects/{projectId}/unsuspend", null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    // ---------- Helpers ----------

    private static object EditBody(string name, Guid categoryId) =>
        new { name, description = "Edited", visibility = "Public", categoryId, technologyIds = Array.Empty<Guid>(), type = "Personal" };

    private static async Task<ProjectDetailsResponse> Project(TestAccount user, Guid projectId) =>
        await (await user.Client.GetAsync($"/api/v1/projects/{projectId}")).ReadAsync<ProjectDetailsResponse>();

    private async Task<IReadOnlyList<ProjectSummaryResponse>> ListedProjects(string name) =>
        (await (await factory.CreateClient().GetAsync($"/api/v1/projects?search={Uri.EscapeDataString(name)}&pageSize=100"))
            .ReadAsync<PagedResponse<ProjectSummaryResponse>>()).Items;

    private async Task<IReadOnlyList<TeamSummaryResponse>> ListedTeams(string name) =>
        (await (await factory.CreateClient().GetAsync($"/api/v1/teams?search={Uri.EscapeDataString(name)}&pageSize=100"))
            .ReadAsync<PagedResponse<TeamSummaryResponse>>()).Items;
}
