using System.Net;
using Freeqy.Api.IntegrationTests.Endorsements;
using Freeqy.Api.IntegrationTests.Files;
using Freeqy.Api.IntegrationTests.Infrastructure;
using Freeqy.Api.IntegrationTests.Kanban;
using Freeqy.Api.IntegrationTests.Messaging;
using Freeqy.Api.IntegrationTests.Milestones;
using Freeqy.Application.Features.Portfolios;
using Freeqy.Application.Features.Showcases;
using Freeqy.Domain.Projects;

namespace Freeqy.Api.IntegrationTests.Showcases;

[Collection(ApiCollection.Name)]
public sealed class ShowcaseEndpointsTests(FreeqyApiFactory factory)
{
    private static readonly object Text = new
    {
        summary = "A study planner for university students",
        body = "## What it does\nPlans your week around exams.",
        demoUrl = "https://planner.example.com",
        repoUrl = "https://github.com/acme/planner",
        links = new[] { new { label = "Video", url = "https://youtu.be/demo" } }
    };

    // ---------- Happy path ----------

    [Fact]
    public async Task A_manager_builds_a_showcase_that_goes_live_when_the_completed_project_is_public()
    {
        var owner = await factory.CreateUserAsync("Omar", "Owner");
        var member = await factory.CreateUserAsync("Mona", "Member");
        var technology = await Phase3Scenario.CreateCatalogItem(factory, "technologies");
        var projectId = await Phase3Scenario.CreateProject(factory, owner, status: "Active", technologyIds: [technology], join: member);
        await TasksScenario.Create(member, projectId, new { title = "Calendar view" });

        await Update(owner, projectId, Text);
        var first = await Upload(owner, projectId, "Home screen");
        var second = await Upload(owner, projectId);
        (await owner.Client.PutAsync($"/api/v1/projects/{projectId}/showcase/images/{second}/cover", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await owner.Client.PutJsonAsync($"/api/v1/projects/{projectId}/showcase/images/order", new { imageIds = new[] { second, first } }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await owner.Client.PostAsync($"/api/v1/projects/{projectId}/showcase/publish", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        // Published, but the project is still Active
        (await factory.CreateClient().GetAsync($"/api/v1/projects/{projectId}/showcase")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        var draft = await Draft(owner, projectId);
        (draft.IsPublished, draft.IsLive, draft.CanEdit).ShouldBe((true, false, true));

        await Phase3Scenario.SetStatus(owner, projectId, "Completed");

        var response = await factory.CreateClient().GetAsync($"/api/v1/projects/{projectId}/showcase");
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var raw = await response.Content.ReadAsStringAsync();
        raw.ShouldNotContain(member.Email, Case.Insensitive);
        raw.ShouldNotContain(owner.Email, Case.Insensitive);
        raw.ShouldNotContain("phone", Case.Insensitive);

        var showcase = await response.ReadAsync<ShowcaseResponse>();
        (showcase.ProjectId, showcase.Status, showcase.Summary, showcase.DemoUrl, showcase.RepoUrl)
            .ShouldBe((projectId, ProjectStatus.Completed, "A study planner for university students", "https://planner.example.com", "https://github.com/acme/planner"));
        showcase.Body.ShouldStartWith("## What it does");
        showcase.Links.ShouldHaveSingleItem().ShouldBe(new ShowcaseLinkResponse("Video", "https://youtu.be/demo"));
        showcase.Images.Select(i => (i.Id, i.Position, i.IsCover)).ShouldBe([(second, 0, true), (first, 1, false)]);
        showcase.Images[1].Caption.ShouldBe("Home screen");
        showcase.CoverImageUrl.ShouldBe(showcase.Images[0].Url);
        showcase.Technologies.ShouldHaveSingleItem().TechnologyId.ShouldBe(technology);
        showcase.PublishedAt.ShouldNotBeNull();

        showcase.Members.Select(m => (m.UserId, m.Role, m.IsCurrentMember)).ShouldBe([(owner.Id, ProjectRole.Owner, true), (member.Id, ProjectRole.Member, true)]);
        showcase.Members[1].Contribution.TasksCreated.ShouldBe(1);

        // The portfolio links to it
        var project = (await (await factory.CreateClient().GetAsync($"/api/v1/portfolio/{member.UserName}")).ReadAsync<PortfolioResponse>())
            .Projects.ShouldHaveSingleItem();
        (project.HasShowcase, project.ShowcaseCoverUrl).ShouldBe((true, showcase.CoverImageUrl));
    }

    [Fact]
    public async Task Former_members_show_with_their_last_role_and_supervisors_are_listed()
    {
        var owner = await factory.CreateUserAsync();
        var former = await factory.CreateUserAsync();
        var supervisor = await factory.CreateUserAsync();
        var projectId = await Phase3Scenario.CreateProject(factory, owner, type: "Graduation", status: "Active");
        await MessagingScenario.JoinProject(owner, projectId, former, "Lead");
        (await former.Client.PostAsync($"/api/v1/projects/{projectId}/leave", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var invitationId = await MilestonesScenario.Invite(owner, projectId, supervisor.Email);
        (await supervisor.Client.PostAsync($"/api/v1/supervisor-invitations/{invitationId}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await Publish(owner, projectId);

        var showcase = await Get(projectId);
        var left = showcase.Members.Single(m => m.UserId == former.Id);
        (left.IsCurrentMember, left.Role).ShouldBe((false, ProjectRole.Lead));
        showcase.Supervisors.ShouldHaveSingleItem().UserId.ShouldBe(supervisor.Id);
    }

    // ---------- What never shows ----------

    [Fact]
    public async Task The_public_page_is_404_while_the_project_is_private_active_or_the_showcase_unpublished()
    {
        var owner = await factory.CreateUserAsync();
        var projectId = await Publish(owner, await Phase3Scenario.CreateProject(factory, owner));
        (await Get(projectId)).ProjectId.ShouldBe(projectId);
        var categoryId = await Phase3Scenario.CreateCatalogItem(factory, "categories");

        await ExpectHidden(projectId, () => owner.Client.PutJsonAsync($"/api/v1/projects/{projectId}", Details("Private", categoryId)),
            () => owner.Client.PutJsonAsync($"/api/v1/projects/{projectId}", Details("Public", categoryId)));
        await ExpectHidden(projectId, () => owner.Client.PutJsonAsync($"/api/v1/projects/{projectId}/status", new { status = "Active" }),
            () => owner.Client.PutJsonAsync($"/api/v1/projects/{projectId}/status", new { status = "Completed" }));
        await ExpectHidden(projectId, () => owner.Client.PostAsync($"/api/v1/projects/{projectId}/showcase/unpublish", null),
            () => owner.Client.PostAsync($"/api/v1/projects/{projectId}/showcase/publish", null));

        (await factory.CreateClient().GetAsync($"/api/v1/projects/{Guid.NewGuid()}/showcase")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Members_with_a_private_portfolio_or_who_hid_the_project_are_left_out()
    {
        var owner = await factory.CreateUserAsync();
        var shy = await factory.CreateUserAsync();
        var hider = await factory.CreateUserAsync();
        var projectId = await Phase3Scenario.CreateProject(factory, owner, join: shy);
        await MessagingScenario.JoinProject(owner, projectId, hider);
        await Publish(owner, projectId);
        (await shy.Client.PutJsonAsync("/api/v1/users/me/portfolio/visibility", new { isPrivate = true })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await hider.Client.PutAsync($"/api/v1/users/me/portfolio/hidden-projects/{projectId}", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var showcase = await Get(projectId);
        showcase.Members.ShouldHaveSingleItem().UserId.ShouldBe(owner.Id);
    }

    // ---------- Access ----------

    [Fact]
    public async Task Members_and_supervisors_read_the_draft_but_only_managers_edit()
    {
        var owner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var supervisor = await factory.CreateUserAsync();
        var outsider = await factory.CreateUserAsync();
        var projectId = await Phase3Scenario.CreateProject(factory, owner, status: "Active", join: member);
        var invitationId = await MilestonesScenario.Invite(owner, projectId, supervisor.Email);
        (await supervisor.Client.PostAsync($"/api/v1/supervisor-invitations/{invitationId}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var privateId = await Phase3Scenario.CreateProject(factory, owner, visibility: "Private");

        // No showcase yet
        (await owner.Client.GetAsync($"/api/v1/projects/{projectId}/showcase/draft")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        await Update(owner, projectId, Text);

        (await Draft(member, projectId)).CanEdit.ShouldBeFalse();
        (await Draft(supervisor, projectId)).CanEdit.ShouldBeFalse();
        var outsiderDraft = await outsider.Client.GetAsync($"/api/v1/projects/{projectId}/showcase/draft");
        outsiderDraft.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await outsiderDraft.ErrorCodeAsync()).ShouldBe("Showcase.NotAMember");

        foreach (var user in new[] { member, supervisor, outsider })
        {
            var edit = await user.Client.PutJsonAsync($"/api/v1/projects/{projectId}/showcase", Text);
            edit.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await edit.ErrorCodeAsync()).ShouldBe("Showcase.NotAllowed");
            (await user.Client.PostAsync($"/api/v1/projects/{projectId}/showcase/publish", null)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await user.Client.PostAsync($"/api/v1/projects/{projectId}/showcase/images", FilesScenario.Form(FilesScenario.Png, "a.png")))
                .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        }

        // A private project stays hidden from outsiders
        var hidden = await outsider.Client.PutJsonAsync($"/api/v1/projects/{privateId}/showcase", Text);
        hidden.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await hidden.ErrorCodeAsync()).ShouldBe("Project.NotFound");
        (await outsider.Client.GetAsync($"/api/v1/projects/{privateId}/showcase/draft")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await outsider.Client.GetAsync($"/api/v1/projects/{privateId}/showcase")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Showcase_edit_routes_need_a_signed_in_user()
    {
        var anonymous = factory.CreateClient();
        var id = Guid.NewGuid();
        (await anonymous.GetAsync($"/api/v1/projects/{id}/showcase/draft")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.PutJsonAsync($"/api/v1/projects/{id}/showcase", Text)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.PostAsync($"/api/v1/projects/{id}/showcase/publish", null)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.PostAsync($"/api/v1/projects/{id}/showcase/images", FilesScenario.Form(FilesScenario.Png, "a.png"))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.DeleteAsync($"/api/v1/projects/{id}/showcase/images/{id}")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    // ---------- Rules ----------

    [Fact]
    public async Task Publishing_needs_a_summary_and_links_must_be_http()
    {
        var owner = await factory.CreateUserAsync();
        var projectId = await Phase3Scenario.CreateProject(factory, owner);

        (await owner.Client.PostAsync($"/api/v1/projects/{projectId}/showcase/publish", null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        await Update(owner, projectId, new { body = "Only a body" });
        var publish = await owner.Client.PostAsync($"/api/v1/projects/{projectId}/showcase/publish", null);
        publish.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await publish.ErrorCodeAsync()).ShouldBe("Showcase.SummaryRequired");

        (await owner.Client.PutJsonAsync($"/api/v1/projects/{projectId}/showcase", new { summary = "x", demoUrl = "javascript:alert(1)" }))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var sixLinks = Enumerable.Range(0, 6).Select(i => new { label = $"L{i}", url = "https://x.test" }).ToArray();
        (await owner.Client.PutJsonAsync($"/api/v1/projects/{projectId}/showcase", new { summary = "x", links = sixLinks }))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Images_are_checked_limited_and_deleted_from_storage()
    {
        var owner = await factory.CreateUserAsync();
        var projectId = await Phase3Scenario.CreateProject(factory, owner);

        var notAnImage = await owner.Client.PostAsync($"/api/v1/projects/{projectId}/showcase/images", FilesScenario.Form(FilesScenario.Pdf, "a.png"));
        notAnImage.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await notAnImage.ErrorCodeAsync()).ShouldBe("Showcase.UnsupportedImage");

        var before = factory.Files.Count;
        var ids = new List<Guid>();
        for (var i = 0; i < 8; i++)
            ids.Add(await Upload(owner, projectId));
        factory.Files.Count.ShouldBe(before + 8);

        var ninth = await owner.Client.PostAsync($"/api/v1/projects/{projectId}/showcase/images", FilesScenario.Form(FilesScenario.Png, "i.png"));
        ninth.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await ninth.ErrorCodeAsync()).ShouldBe("Showcase.TooManyImages");
        factory.Files.Count.ShouldBe(before + 8);

        var badOrder = await owner.Client.PutJsonAsync($"/api/v1/projects/{projectId}/showcase/images/order", new { imageIds = ids.Take(3) });
        (await badOrder.ErrorCodeAsync()).ShouldBe("Showcase.InvalidOrder");

        // Deleting the cover passes it on
        (await owner.Client.DeleteAsync($"/api/v1/projects/{projectId}/showcase/images/{ids[0]}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        factory.Files.Count.ShouldBe(before + 7);
        var draft = await Draft(owner, projectId);
        draft.Showcase.Images.First(i => i.IsCover).Id.ShouldBe(ids[1]);
        (await owner.Client.DeleteAsync($"/api/v1/projects/{projectId}/showcase/images/{ids[0]}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        (await owner.Client.PutJsonAsync($"/api/v1/projects/{projectId}/showcase/images/{ids[1]}", new { caption = "Dashboard" }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await Draft(owner, projectId)).Showcase.Images.Single(i => i.Id == ids[1]).Caption.ShouldBe("Dashboard");
    }

    [Fact]
    public async Task Deleting_the_project_deletes_the_showcase_and_its_images()
    {
        var owner = await factory.CreateUserAsync();
        var projectId = await Phase3Scenario.CreateProject(factory, owner);
        var before = factory.Files.Count;
        await Upload(owner, projectId);
        await Upload(owner, projectId);
        factory.Files.Count.ShouldBe(before + 2);

        (await owner.Client.DeleteAsync($"/api/v1/projects/{projectId}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        factory.Files.Count.ShouldBe(before);
        (await factory.CreateClient().GetAsync($"/api/v1/projects/{projectId}/showcase")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    // ---------- Helpers ----------

    private sealed record IdResponse(Guid Id);

    private static object Details(string visibility, Guid categoryId) =>
        new { name = $"Project {Guid.NewGuid():N}"[..20], visibility, type = "Personal", categoryId, technologyIds = Array.Empty<Guid>() };

    /// <summary>Hides the live page with <paramref name="hide"/>, then brings it back with <paramref name="restore"/>.</summary>
    private async Task ExpectHidden(Guid projectId, Func<Task<HttpResponseMessage>> hide, Func<Task<HttpResponseMessage>> restore)
    {
        (await hide()).IsSuccessStatusCode.ShouldBeTrue();
        var response = await factory.CreateClient().GetAsync($"/api/v1/projects/{projectId}/showcase");
        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await response.ErrorCodeAsync()).ShouldBe("Showcase.NotFound");

        (await restore()).IsSuccessStatusCode.ShouldBeTrue();
        (await Get(projectId)).ProjectId.ShouldBe(projectId);
    }

    /// <summary>Writes the text, publishes, and completes the project so the page is live.</summary>
    private static async Task<Guid> Publish(TestAccount owner, Guid projectId)
    {
        await Update(owner, projectId, Text);
        (await owner.Client.PostAsync($"/api/v1/projects/{projectId}/showcase/publish", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await Phase3Scenario.SetStatus(owner, projectId, "Completed");
        return projectId;
    }

    private static async Task Update(TestAccount user, Guid projectId, object body)
    {
        var response = await user.Client.PutJsonAsync($"/api/v1/projects/{projectId}/showcase", body);
        response.StatusCode.ShouldBe(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
    }

    private static async Task<Guid> Upload(TestAccount user, Guid projectId, string? caption = null)
    {
        var form = FilesScenario.Form(FilesScenario.Png, "shot.png");
        if (caption is not null)
            form.Add(new StringContent(caption), "caption");
        var response = await user.Client.PostAsync($"/api/v1/projects/{projectId}/showcase/images", form);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.ReadAsync<IdResponse>()).Id;
    }

    private async Task<ShowcaseResponse> Get(Guid projectId)
    {
        var response = await factory.CreateClient().GetAsync($"/api/v1/projects/{projectId}/showcase");
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.ReadAsync<ShowcaseResponse>();
    }

    private static async Task<ShowcaseDraftResponse> Draft(TestAccount user, Guid projectId)
    {
        var response = await user.Client.GetAsync($"/api/v1/projects/{projectId}/showcase/draft");
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.ReadAsync<ShowcaseDraftResponse>();
    }
}
