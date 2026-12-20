using System.Net;
using Freeqy.Api.IntegrationTests.Activities;
using Freeqy.Api.IntegrationTests.Infrastructure;
using Freeqy.Api.IntegrationTests.Kanban;
using Freeqy.Api.IntegrationTests.Messaging;
using Freeqy.Api.IntegrationTests.Milestones;
using Freeqy.Application.Features.Portfolios;
using Freeqy.Domain.Projects;

namespace Freeqy.Api.IntegrationTests.Portfolios;

[Collection(ApiCollection.Name)]
public sealed class PortfolioEndpointsTests(FreeqyApiFactory factory)
{
    private readonly MessagingScenario _s = new(factory);

    // ---------- Happy paths ----------

    [Fact]
    public async Task Anyone_reads_a_portfolio_with_role_contribution_and_technologies()
    {
        var owner = await factory.CreateUserAsync();
        var me = await factory.CreateUserAsync("Mona", "Adel");
        var dotnet = await CreateCatalogItem("technologies");
        var react = await CreateCatalogItem("technologies");
        var projectId = await CreateProject(owner, technologyIds: [dotnet, react]);
        var secondId = await CreateProject(owner, technologyIds: [dotnet]);
        await MessagingScenario.JoinProject(owner, projectId, me, "Lead");
        await MessagingScenario.JoinProject(owner, secondId, me);

        // Two tasks created, one finished (moving it to Done twice counts the task once)
        var taskId = await TasksScenario.Create(me, projectId, new { title = "Login page" });
        await TasksScenario.Create(me, projectId, new { title = "Signup page" });
        await ActivityScenario.Move(me, taskId, "InProgress");
        await ActivityScenario.Move(me, taskId, "Done");
        await ActivityScenario.Move(me, taskId, "Review");
        await ActivityScenario.Move(me, taskId, "Done");

        // A milestone I submitted and the owner approved
        var milestoneId = await MilestonesScenario.Create(owner, projectId, new { title = "SRS" });
        await MilestonesScenario.Status(me, milestoneId, "Start");
        await MilestonesScenario.Status(me, milestoneId, "Submit");
        await Review(owner, milestoneId);

        await SetStatus(owner, projectId, "Completed");
        await SetStatus(owner, secondId, "Active");

        var response = await factory.CreateClient().GetAsync($"/api/v1/portfolio/{me.UserName}");
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var raw = await response.Content.ReadAsStringAsync();
        raw.ShouldNotContain(me.Email, Case.Insensitive);
        raw.ShouldNotContain("\"email\"", Case.Insensitive);
        raw.ShouldNotContain("phone", Case.Insensitive);

        var portfolio = await response.ReadAsync<PortfolioResponse>();
        (portfolio.UserId, portfolio.UserName, portfolio.FirstName, portfolio.IsPrivate).ShouldBe((me.Id, me.UserName, "Mona", false));
        portfolio.Projects.Select(p => p.ProjectId).ShouldBe([projectId, secondId]); // Completed first

        var project = portfolio.Projects[0];
        (project.Status, project.Role, project.IsCurrentMember, project.IsHidden).ShouldBe((ProjectStatus.Completed, ProjectRole.Lead, true, false));
        project.Category.ShouldNotBeNullOrEmpty();
        project.Team.ShouldBeNull();
        project.Technologies.Select(t => t.TechnologyId).ShouldBe([dotnet, react], ignoreOrder: true);
        project.Contribution.ShouldBe(new ContributionResponse(
            TasksCompleted: 1, TasksCreated: 2, MilestonesSubmitted: 1, MilestonesApproved: 1,
            // joined, 2 created, InProgress, Done, Review, Done, milestone started and submitted
            TotalActivity: 9));

        var second = portfolio.Projects[1];
        (second.Role, second.Contribution.TotalActivity).ShouldBe((ProjectRole.Member, 1));

        portfolio.Totals.ShouldBe(new PortfolioTotalsResponse(
            Projects: 2, CompletedProjects: 1, TasksCompleted: 1, TasksCreated: 2, MilestonesSubmitted: 1, MilestonesApproved: 1, SupervisedProjects: 0, Endorsements: 0));
        portfolio.Technologies.Select(t => (t.TechnologyId, t.ProjectCount)).ShouldBe([(dotnet, 2), (react, 1)]);
        portfolio.Supervised.ShouldBeEmpty();

        // The approval goes to the submitter, not to the owner who approved it
        var ownerPortfolio = await Get(factory.CreateClient(), owner.UserName);
        ownerPortfolio.Projects.Single(p => p.ProjectId == projectId).Contribution.MilestonesApproved.ShouldBe(0);
        ownerPortfolio.Projects.Single(p => p.ProjectId == projectId).Role.ShouldBe(ProjectRole.Owner);
    }

    [Fact]
    public async Task A_former_member_keeps_the_project_with_their_last_role()
    {
        var owner = await factory.CreateUserAsync();
        var me = await factory.CreateUserAsync();
        var leftId = await CreateProject(owner, status: "Active");
        var removedId = await CreateProject(owner, status: "Active");
        await MessagingScenario.JoinProject(owner, leftId, me, "Lead");
        await MessagingScenario.JoinProject(owner, removedId, me);
        (await owner.Client.PutJsonAsync($"/api/v1/projects/{removedId}/members/{me.Id}/role", new { role = "Lead" }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await TasksScenario.Create(me, leftId, new { title = "Done before leaving" });

        (await me.Client.PostAsync($"/api/v1/projects/{leftId}/leave", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await owner.Client.DeleteAsync($"/api/v1/projects/{removedId}/members/{me.Id}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var portfolio = await Get(factory.CreateClient(), me.UserName);
        var left = portfolio.Projects.Single(p => p.ProjectId == leftId);
        (left.IsCurrentMember, left.Role, left.Contribution.TasksCreated).ShouldBe((false, ProjectRole.Lead, 1));
        var removed = portfolio.Projects.Single(p => p.ProjectId == removedId);
        (removed.IsCurrentMember, removed.Role).ShouldBe((false, ProjectRole.Lead));
    }

    [Fact]
    public async Task Supervised_projects_have_their_own_list()
    {
        var owner = await factory.CreateUserAsync();
        var supervisor = await factory.CreateUserAsync("Sara", "Supervisor");
        var projectId = await CreateProject(owner, type: "Graduation", status: "Active");
        var invitationId = await MilestonesScenario.Invite(owner, projectId, supervisor.Email);
        (await supervisor.Client.PostAsync($"/api/v1/supervisor-invitations/{invitationId}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var milestone = (await MilestonesScenario.List(owner, projectId))[0];
        await MilestonesScenario.Status(owner, milestone.Id, "Start");
        await MilestonesScenario.Status(owner, milestone.Id, "Submit");
        (await supervisor.Client.PostJsonAsync($"/api/v1/milestones/{milestone.Id}/review", new { approve = false, comment = "Add NFRs" }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await MilestonesScenario.Status(owner, milestone.Id, "Submit");
        await Review(supervisor, milestone.Id);

        var portfolio = await Get(factory.CreateClient(), supervisor.UserName);
        portfolio.Projects.ShouldBeEmpty();
        var supervised = portfolio.Supervised.ShouldHaveSingleItem();
        (supervised.ProjectId, supervised.Type, supervised.IsCurrentSupervisor, supervised.MilestonesReviewed)
            .ShouldBe((projectId, ProjectType.Graduation, true, 2));
        portfolio.Totals.SupervisedProjects.ShouldBe(1);

        // The owner submitted it, so the approval is the owner's
        (await Get(factory.CreateClient(), owner.UserName)).Projects.ShouldHaveSingleItem().Contribution.MilestonesApproved.ShouldBe(1);
    }

    [Fact]
    public async Task Hidden_projects_leave_the_public_view_and_stay_on_mine()
    {
        var owner = await factory.CreateUserAsync();
        var me = await factory.CreateUserAsync();
        var keptId = await CreateProject(owner, status: "Active");
        var hiddenId = await CreateProject(owner, status: "Active");
        await MessagingScenario.JoinProject(owner, keptId, me);
        await MessagingScenario.JoinProject(owner, hiddenId, me);

        (await me.Client.PutAsync($"/api/v1/users/me/portfolio/hidden-projects/{hiddenId}", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await me.Client.PutAsync($"/api/v1/users/me/portfolio/hidden-projects/{hiddenId}", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var publicView = await Get(factory.CreateClient(), me.UserName);
        publicView.Projects.ShouldHaveSingleItem().ProjectId.ShouldBe(keptId);
        publicView.Totals.Projects.ShouldBe(1);

        var mine = await Mine(me);
        mine.Projects.Select(p => (p.ProjectId, p.IsHidden)).ShouldBe([(keptId, false), (hiddenId, true)], ignoreOrder: true);
        mine.Totals.Projects.ShouldBe(1);

        (await me.Client.DeleteAsync($"/api/v1/users/me/portfolio/hidden-projects/{hiddenId}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await me.Client.DeleteAsync($"/api/v1/users/me/portfolio/hidden-projects/{hiddenId}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await Get(factory.CreateClient(), me.UserName)).Projects.Count.ShouldBe(2);
    }

    [Fact]
    public async Task A_private_portfolio_is_404_to_everyone_but_its_owner()
    {
        var me = await factory.CreateUserAsync();
        var other = await factory.CreateUserAsync();

        (await me.Client.PutJsonAsync("/api/v1/users/me/portfolio/visibility", new { isPrivate = true })).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var anonymous = await factory.CreateClient().GetAsync($"/api/v1/portfolio/{me.UserName}");
        anonymous.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await anonymous.ErrorCodeAsync()).ShouldBe("Portfolio.NotFound");
        (await other.Client.GetAsync($"/api/v1/portfolio/{me.UserName}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await me.Client.GetAsync($"/api/v1/portfolio/{me.UserName}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await Mine(me)).IsPrivate.ShouldBeTrue();

        (await me.Client.PutJsonAsync("/api/v1/users/me/portfolio/visibility", new { isPrivate = false })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await Get(factory.CreateClient(), me.UserName)).IsPrivate.ShouldBeFalse();
    }

    // ---------- What never shows ----------

    [Fact]
    public async Task Private_unlisted_status_and_deleted_projects_never_show()
    {
        var owner = await factory.CreateUserAsync();
        var me = await factory.CreateUserAsync();
        var shownId = await CreateProject(owner, status: "Active");
        var privateId = await CreateProject(owner, visibility: "Private", status: "Active");
        var planningId = await CreateProject(owner);
        var archivedId = await CreateProject(owner, status: "Active");
        var deletedId = await CreateProject(owner, status: "Active");
        foreach (var id in new[] { shownId, privateId, planningId, archivedId, deletedId })
            await MessagingScenario.JoinProject(owner, id, me);
        await SetStatus(owner, archivedId, "Archived");
        await TasksScenario.Create(me, privateId, new { title = "Secret roadmap" });
        await SetStatus(owner, privateId, "Completed");
        (await owner.Client.DeleteAsync($"/api/v1/projects/{deletedId}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var response = await factory.CreateClient().GetAsync($"/api/v1/portfolio/{me.UserName}");
        var raw = await response.Content.ReadAsStringAsync();
        raw.ShouldNotContain(privateId.ToString());
        raw.ShouldNotContain("Secret roadmap");
        var portfolio = await response.ReadAsync<PortfolioResponse>();
        portfolio.Projects.ShouldHaveSingleItem().ProjectId.ShouldBe(shownId);

        // The owner's view hides them too: they aren't portfolio projects at all
        (await Mine(me)).Projects.ShouldHaveSingleItem().ProjectId.ShouldBe(shownId);
    }

    [Fact]
    public async Task A_private_team_name_never_shows_but_a_public_one_does()
    {
        var lead = await factory.CreateUserAsync();
        var publicTeamId = await MessagingScenario.CreateTeam(lead);
        var privateTeamId = await CreateTeam(lead, "Private");
        var publicTeamProject = await CreateProject(lead, teamId: publicTeamId, status: "Active");
        var privateTeamProject = await CreateProject(lead, teamId: privateTeamId, status: "Active");

        var portfolio = await Get(factory.CreateClient(), lead.UserName);
        portfolio.Projects.Single(p => p.ProjectId == publicTeamProject).Team!.TeamId.ShouldBe(publicTeamId);
        portfolio.Projects.Single(p => p.ProjectId == privateTeamProject).Team.ShouldBeNull();
        (await (await factory.CreateClient().GetAsync($"/api/v1/portfolio/{lead.UserName}")).Content.ReadAsStringAsync())
            .ShouldNotContain(privateTeamId.ToString());
    }

    // ---------- Access ----------

    [Fact]
    public async Task Missing_and_blocked_accounts_are_404()
    {
        var blocked = await factory.CreateUserAsync();
        var admin = await factory.CreateAdminClientAsync();
        (await admin.PostJsonAsync($"/api/v1/users/{blocked.Id}/block", new { reason = "Spam" })).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var response = await factory.CreateClient().GetAsync($"/api/v1/portfolio/{blocked.UserName}");
        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await response.ErrorCodeAsync()).ShouldBe("Portfolio.NotFound");
        (await factory.CreateClient().GetAsync($"/api/v1/portfolio/nobody-{Guid.NewGuid():N}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Only_projects_on_my_portfolio_can_be_hidden()
    {
        var owner = await factory.CreateUserAsync();
        var me = await factory.CreateUserAsync();
        var notMineId = await CreateProject(owner, status: "Active");
        var privateId = await CreateProject(owner, visibility: "Private", status: "Active");
        await MessagingScenario.JoinProject(owner, privateId, me);

        foreach (var id in new[] { notMineId, privateId, Guid.NewGuid() })
        {
            var hide = await me.Client.PutAsync($"/api/v1/users/me/portfolio/hidden-projects/{id}", null);
            hide.StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await hide.ErrorCodeAsync()).ShouldBe("Portfolio.ProjectNotFound");
            (await me.Client.DeleteAsync($"/api/v1/users/me/portfolio/hidden-projects/{id}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }
    }

    [Fact]
    public async Task My_portfolio_routes_need_a_signed_in_user()
    {
        var anonymous = factory.CreateClient();
        (await anonymous.GetAsync("/api/v1/users/me/portfolio")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.PutJsonAsync("/api/v1/users/me/portfolio/visibility", new { isPrivate = true })).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.PutAsync($"/api/v1/users/me/portfolio/hidden-projects/{Guid.NewGuid()}", null)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.DeleteAsync($"/api/v1/users/me/portfolio/hidden-projects/{Guid.NewGuid()}")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    // ---------- Helpers ----------

    private sealed record IdResponse(Guid Id);

    private async Task<Guid> CreateCatalogItem(string list)
    {
        var admin = await factory.CreateAdminClientAsync();
        var response = await admin.PostJsonAsync($"/api/v1/catalog/{list}", new { name = $"{list} {Guid.NewGuid():N}"[..40] });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.ReadAsync<IdResponse>()).Id;
    }

    private async Task<Guid> CreateProject(
        TestAccount owner, string visibility = "Public", string type = "Personal", string? status = null,
        Guid[]? technologyIds = null, Guid? teamId = null)
    {
        var response = await owner.Client.PostJsonAsync("/api/v1/projects", new
        {
            name = $"Project {Guid.NewGuid():N}"[..20],
            visibility,
            type,
            categoryId = await CreateCatalogItem("categories"),
            technologyIds = technologyIds ?? [],
            teamId
        });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var id = (await response.ReadAsync<IdResponse>()).Id;
        if (status is not null)
            await SetStatus(owner, id, status);
        return id;
    }

    private static async Task<Guid> CreateTeam(TestAccount owner, string visibility)
    {
        var response = await owner.Client.PostJsonAsync("/api/v1/teams", new { name = $"Team {Guid.NewGuid():N}"[..20], visibility });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.ReadAsync<IdResponse>()).Id;
    }

    private static async Task SetStatus(TestAccount user, Guid projectId, string status) =>
        (await user.Client.PutJsonAsync($"/api/v1/projects/{projectId}/status", new { status })).StatusCode.ShouldBe(HttpStatusCode.NoContent);

    private static async Task Review(TestAccount user, Guid milestoneId) =>
        (await user.Client.PostJsonAsync($"/api/v1/milestones/{milestoneId}/review", new { approve = true })).StatusCode.ShouldBe(HttpStatusCode.NoContent);

    private static async Task<PortfolioResponse> Get(HttpClient client, string userName)
    {
        var response = await client.GetAsync($"/api/v1/portfolio/{userName}");
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.ReadAsync<PortfolioResponse>();
    }

    private static async Task<PortfolioResponse> Mine(TestAccount user)
    {
        var response = await user.Client.GetAsync("/api/v1/users/me/portfolio");
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.ReadAsync<PortfolioResponse>();
    }
}
