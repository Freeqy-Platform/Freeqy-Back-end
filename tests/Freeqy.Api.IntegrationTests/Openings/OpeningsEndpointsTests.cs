using System.Net;
using Freeqy.Api.IntegrationTests.Infrastructure;
using Freeqy.Api.IntegrationTests.Messaging;
using Freeqy.Api.IntegrationTests.Notifications;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Catalog;
using Freeqy.Application.Features.Messaging;
using Freeqy.Application.Features.Openings;
using Freeqy.Application.Features.Projects;
using Freeqy.Application.Features.Teams;
using Freeqy.Domain.Messaging;
using Freeqy.Domain.Notifications;
using Freeqy.Domain.Openings;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;

namespace Freeqy.Api.IntegrationTests.Openings;

[Collection(ApiCollection.Name)]
public sealed class OpeningsEndpointsTests(FreeqyApiFactory factory)
{
    private readonly MessagingScenario _s = new(factory);

    // ---------- Happy paths ----------

    [Fact]
    public async Task Lead_opens_a_role_applicant_is_accepted_into_the_project_and_everyone_is_notified()
    {
        var owner = await factory.CreateUserAsync();
        var lead = await factory.CreateUserAsync("Lina", "Lead");
        var applicant = await factory.CreateUserAsync("Adam", "Applicant");
        var other = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        await MessagingScenario.JoinProject(owner, projectId, lead, "Lead");
        var skillId = await OpeningsScenario.CreateSkill(factory);
        await NotificationsScenario.ClearAll(owner, lead);

        var openingId = await OpeningsScenario.CreateForProject(lead, projectId, OpeningsScenario.Body([skillId], seats: 1));

        var details = await OpeningsScenario.Get(applicant, openingId);
        details.Title.ShouldBe("Flutter Developer");
        details.ProjectId.ShouldBe(projectId);
        details.Skills.ShouldHaveSingleItem().Id.ShouldBe(skillId);
        details.Status.ShouldBe(OpeningStatus.Open);
        details.TakesRequests.ShouldBeTrue();
        details.CanManage.ShouldBeFalse();
        details.PendingRequestCount.ShouldBeNull();
        details.CreatedBy.UserId.ShouldBe(lead.Id);

        var requestId = await OpeningsScenario.Apply(applicant, openingId, "I have shipped two Flutter apps.");
        var otherRequestId = await OpeningsScenario.Apply(other, openingId);

        // New requests reach every manager
        var received = (await NotificationsScenario.List(lead)).Items.Single(n => n.JoinRequestId == requestId);
        received.Type.ShouldBe(NotificationType.JoinRequestReceived);
        received.OpeningId.ShouldBe(openingId);
        received.ProjectId.ShouldBe(projectId);
        received.Actor!.UserId.ShouldBe(applicant.Id);
        received.Body.ShouldBe($"Adam Applicant asked to join the project {details.HostName} as Flutter Developer.");
        (await NotificationsScenario.Types(owner)).ShouldBe([NotificationType.JoinRequestReceived, NotificationType.JoinRequestReceived]);

        var pending = await OpeningsScenario.Requests(owner, openingId);
        pending.Items.Select(r => r.Id).ShouldBe([otherRequestId, requestId]);
        pending.Items.Single(r => r.Id == requestId).Message.ShouldBe("I have shipped two Flutter apps.");
        (await OpeningsScenario.Get(owner, openingId)).PendingRequestCount.ShouldBe(2);
        await NotificationsScenario.ClearAll(owner, lead, applicant, other);

        (await lead.Client.PostAsync($"/api/v1/openings/requests/{requestId}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        // The applicant is a plain member, the only seat is taken and the other request was rejected
        var project = await (await applicant.Client.GetAsync($"/api/v1/projects/{projectId}")).ReadAsync<ProjectDetailsResponse>();
        project.MyRole.ShouldBe(ProjectRole.Member);
        var opening = await OpeningsScenario.Get(owner, openingId);
        opening.Status.ShouldBe(OpeningStatus.Filled);
        opening.FilledSeats.ShouldBe(1);
        opening.TakesRequests.ShouldBeFalse();

        var accepted = (await NotificationsScenario.List(applicant)).Items.ShouldHaveSingleItem();
        accepted.Type.ShouldBe(NotificationType.JoinRequestAccepted);
        accepted.JoinRequestId.ShouldBe(requestId);
        accepted.Body.ShouldBe($"Lina Lead accepted your request to join the project {project.Name} as Flutter Developer.");
        (await NotificationsScenario.Types(owner)).ShouldBe([NotificationType.ProjectMemberJoined]);
        (await NotificationsScenario.Types(lead)).ShouldBeEmpty();

        var rejected = (await NotificationsScenario.List(other)).Items.ShouldHaveSingleItem();
        rejected.Type.ShouldBe(NotificationType.JoinRequestRejected);
        rejected.JoinRequestId.ShouldBe(otherRequestId);
        rejected.Actor.ShouldBeNull();
        rejected.Body.ShouldEndWith(Opening.FilledReason);
        (await OpeningsScenario.Mine(other)).Items.ShouldHaveSingleItem().Status.ShouldBe(JoinRequestStatus.Rejected);

        // Joining by request runs the same membership sync as invitations: the project conversation includes them
        var conversations = await MessagingScenario.Conversations(applicant, "type=Project");
        conversations.Items.ShouldContain(c => c.ProjectId == projectId);
    }

    [Fact]
    public async Task Team_applicant_withdraws_is_rejected_with_a_reason_applies_again_and_joins()
    {
        var owner = await factory.CreateUserAsync();
        var admin = await factory.CreateUserAsync();
        var applicant = await factory.CreateUserAsync();
        var teamId = await MessagingScenario.CreateTeam(owner);
        await MessagingScenario.JoinTeam(owner, teamId, admin, "Admin");
        var skillId = await OpeningsScenario.CreateSkill(factory);
        var openingId = await OpeningsScenario.CreateForTeam(admin, teamId, OpeningsScenario.Body([skillId], seats: 3));

        var first = await OpeningsScenario.Apply(applicant, openingId);
        var twice = await applicant.Client.PostJsonAsync($"/api/v1/openings/{openingId}/requests", new { });
        twice.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await twice.ErrorCodeAsync()).ShouldBe("Opening.AlreadyApplied");
        (await applicant.Client.PostAsync($"/api/v1/openings/requests/{first}/withdraw", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var second = await OpeningsScenario.Apply(applicant, openingId);
        await NotificationsScenario.ClearAll(applicant);
        (await admin.Client.PostJsonAsync($"/api/v1/openings/requests/{second}/reject", new { reason = "We need more Dart experience." }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var rejected = (await NotificationsScenario.List(applicant)).Items.ShouldHaveSingleItem();
        rejected.Type.ShouldBe(NotificationType.JoinRequestRejected);
        rejected.TeamId.ShouldBe(teamId);
        rejected.Actor!.UserId.ShouldBe(admin.Id);
        rejected.Body.ShouldEndWith("Reason: We need more Dart experience.");

        var third = await OpeningsScenario.Apply(applicant, openingId);
        (await OpeningsScenario.Mine(applicant)).Items.Select(r => (r.Id, r.Status))
            .ShouldBe([(third, JoinRequestStatus.Pending), (second, JoinRequestStatus.Rejected), (first, JoinRequestStatus.Withdrawn)]);
        await NotificationsScenario.ClearAll(owner, admin, applicant);

        (await owner.Client.PostAsync($"/api/v1/openings/requests/{third}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var team = await (await applicant.Client.GetAsync($"/api/v1/teams/{teamId}")).ReadAsync<TeamDetailsResponse>();
        team.MyRole.ShouldBe(TeamRole.Member);
        (await NotificationsScenario.Types(applicant)).ShouldBe([NotificationType.JoinRequestAccepted]);
        (await NotificationsScenario.Types(admin)).ShouldBe([NotificationType.TeamMemberJoined]);
        (await OpeningsScenario.Get(owner, openingId)).Status.ShouldBe(OpeningStatus.Open);

        // Members can't apply again
        var member = await applicant.Client.PostJsonAsync($"/api/v1/openings/{openingId}/requests", new { });
        member.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await member.ErrorCodeAsync()).ShouldBe("Opening.AlreadyMember");
    }

    [Fact]
    public async Task Browse_lists_public_openings_and_filters_by_skill()
    {
        var owner = await factory.CreateUserAsync();
        var viewer = await factory.CreateUserAsync();
        var publicProject = await _s.CreateProject(owner);
        var privateProject = await _s.CreateProject(owner, visibility: "Private");
        var skillId = await OpeningsScenario.CreateSkill(factory);
        var openingId = await OpeningsScenario.CreateForProject(owner, publicProject, OpeningsScenario.Body([skillId]));
        var hiddenId = await OpeningsScenario.CreateForProject(owner, privateProject, OpeningsScenario.Body([skillId]));

        var bySkill = await (await viewer.Client.GetAsync($"/api/v1/openings?skillId={skillId}")).ReadAsync<PagedResponse<OpeningSummaryResponse>>();
        bySkill.Items.Select(o => o.Id).ShouldBe([openingId]);
        bySkill.Items[0].Skills.ShouldHaveSingleItem().Id.ShouldBe(skillId);
        bySkill.Items[0].MyRequest.ShouldBeNull();

        // Closed openings drop out of lists unless asked for
        (await owner.Client.PostAsync($"/api/v1/openings/{openingId}/close", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await (await viewer.Client.GetAsync($"/api/v1/openings?skillId={skillId}")).ReadAsync<PagedResponse<OpeningSummaryResponse>>())
            .Items.ShouldBeEmpty();
        (await OpeningsScenario.ProjectOpenings(viewer, publicProject)).Items.ShouldBeEmpty();
        (await OpeningsScenario.ProjectOpenings(viewer, publicProject, "includeClosed=true")).Items.ShouldHaveSingleItem().Id.ShouldBe(openingId);
        (await OpeningsScenario.ProjectOpenings(owner, privateProject)).Items.ShouldHaveSingleItem().Id.ShouldBe(hiddenId);

        var closed = await viewer.Client.PostJsonAsync($"/api/v1/openings/{openingId}/requests", new { });
        closed.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await closed.ErrorCodeAsync()).ShouldBe("Opening.NotOpen");
    }

    [Fact]
    public async Task Deleting_the_project_rejects_pending_requests_and_notifies_applicants()
    {
        var owner = await factory.CreateUserAsync();
        var applicant = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        var openingId = await OpeningsScenario.CreateForProject(owner, projectId, OpeningsScenario.Body([await OpeningsScenario.CreateSkill(factory)]));
        var requestId = await OpeningsScenario.Apply(applicant, openingId);
        await NotificationsScenario.ClearAll(applicant);

        (await owner.Client.DeleteAsync($"/api/v1/projects/{projectId}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var notification = (await NotificationsScenario.List(applicant)).Items.ShouldHaveSingleItem();
        notification.Type.ShouldBe(NotificationType.JoinRequestRejected);
        notification.JoinRequestId.ShouldBe(requestId);
        notification.Body.ShouldEndWith("The project was deleted.");
        var request = (await OpeningsScenario.Mine(applicant)).Items.ShouldHaveSingleItem();
        request.Status.ShouldBe(JoinRequestStatus.Rejected);
        request.RejectionReason.ShouldBe("The project was deleted.");
    }

    [Fact]
    public async Task Manager_edits_seats_and_skills_with_catalog_rules()
    {
        var owner = await factory.CreateUserAsync();
        var user = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        var skillId = await OpeningsScenario.CreateSkill(factory);
        var otherSkillId = await OpeningsScenario.CreateSkill(factory);
        var openingId = await OpeningsScenario.CreateForProject(owner, projectId, OpeningsScenario.Body([skillId]));

        var update = await owner.Client.PutJsonAsync($"/api/v1/openings/{openingId}",
            OpeningsScenario.Body([skillId, otherSkillId], seats: 4, title: "Backend Developer", closesAt: DateTimeOffset.UtcNow.AddDays(7)));
        update.StatusCode.ShouldBe(HttpStatusCode.NoContent, await update.Content.ReadAsStringAsync());
        var opening = await OpeningsScenario.Get(owner, openingId);
        opening.Title.ShouldBe("Backend Developer");
        opening.Seats.ShouldBe(4);
        opening.Skills.Select(s => s.Id).ShouldBe([skillId, otherSkillId], ignoreOrder: true);
        opening.ClosesAt!.Value.Kind.ShouldBe(DateTimeKind.Utc);

        // Pending (suggested) skills can't be required
        var suggested = await (await user.Client.PostJsonAsync("/api/v1/catalog/skills/suggestions", new { name = $"Suggested {Guid.NewGuid():N}" }))
            .ReadAsync<CatalogItemResponse>();
        var pendingSkill = await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/openings", OpeningsScenario.Body([suggested.Id]));
        pendingSkill.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await pendingSkill.ErrorCodeAsync()).ShouldBe("Opening.SkillNotFound");

        var noSkills = await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/openings", OpeningsScenario.Body([]));
        noSkills.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await noSkills.ErrorCodeAsync()).ShouldBe("Validation.Failed");

        var past = await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/openings",
            OpeningsScenario.Body([skillId], closesAt: DateTimeOffset.UtcNow.AddHours(-1)));
        past.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await past.ErrorCodeAsync()).ShouldBe("Opening.ClosesInPast");
    }

    // ---------- Errors ----------

    [Fact]
    public async Task Anonymous_callers_get_401_on_protected_routes_and_can_browse_public_openings()
    {
        var anonymous = factory.CreateClient();

        (await anonymous.GetAsync("/api/v1/openings")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await anonymous.GetAsync($"/api/v1/openings/{Guid.NewGuid()}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await anonymous.PostJsonAsync($"/api/v1/projects/{Guid.NewGuid()}/openings", OpeningsScenario.Body([Guid.NewGuid()])))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.PostJsonAsync($"/api/v1/openings/{Guid.NewGuid()}/requests", new { })).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync($"/api/v1/openings/{Guid.NewGuid()}/requests")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync("/api/v1/openings/requests/mine")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.PostAsync($"/api/v1/openings/{Guid.NewGuid()}/close", null)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Plain_members_and_public_outsiders_get_403_on_managing_routes()
    {
        var owner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var outsider = await factory.CreateUserAsync();
        var applicant = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        await MessagingScenario.JoinProject(owner, projectId, member);
        var skillId = await OpeningsScenario.CreateSkill(factory);
        var openingId = await OpeningsScenario.CreateForProject(owner, projectId, OpeningsScenario.Body([skillId]));
        var requestId = await OpeningsScenario.Apply(applicant, openingId);

        var create = await member.Client.PostJsonAsync($"/api/v1/projects/{projectId}/openings", OpeningsScenario.Body([skillId]));
        create.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await create.ErrorCodeAsync()).ShouldBe("Opening.NotAllowed");

        foreach (var user in new[] { member, outsider })
        {
            (await user.Client.PutJsonAsync($"/api/v1/openings/{openingId}", OpeningsScenario.Body([skillId]))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await user.Client.PostAsync($"/api/v1/openings/{openingId}/close", null)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await user.Client.GetAsync($"/api/v1/openings/{openingId}/requests")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await user.Client.PostAsync($"/api/v1/openings/requests/{requestId}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await user.Client.PostJsonAsync($"/api/v1/openings/requests/{requestId}/reject", new { })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        }

        // Outsiders of a public project can see its openings
        (await OpeningsScenario.ProjectOpenings(outsider, projectId)).Items.ShouldHaveSingleItem().Id.ShouldBe(openingId);
    }

    [Fact]
    public async Task Private_hosts_and_missing_items_return_404()
    {
        var owner = await factory.CreateUserAsync();
        var outsider = await factory.CreateUserAsync();
        var applicant = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner, visibility: "Private");
        var openingId = await OpeningsScenario.CreateForProject(owner, projectId, OpeningsScenario.Body([await OpeningsScenario.CreateSkill(factory)]));

        var list = await outsider.Client.GetAsync($"/api/v1/projects/{projectId}/openings");
        list.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await list.ErrorCodeAsync()).ShouldBe("Project.NotFound");
        var get = await outsider.Client.GetAsync($"/api/v1/openings/{openingId}");
        get.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await get.ErrorCodeAsync()).ShouldBe("Opening.NotFound");
        (await outsider.Client.PostJsonAsync($"/api/v1/openings/{openingId}/requests", new { })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await outsider.Client.PostAsync($"/api/v1/openings/{openingId}/close", null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // Someone else's request isn't theirs to withdraw
        var publicProject = await _s.CreateProject(owner);
        var publicOpening = await OpeningsScenario.CreateForProject(owner, publicProject, OpeningsScenario.Body([await OpeningsScenario.CreateSkill(factory)]));
        var requestId = await OpeningsScenario.Apply(applicant, publicOpening);
        var withdraw = await outsider.Client.PostAsync($"/api/v1/openings/requests/{requestId}/withdraw", null);
        withdraw.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await withdraw.ErrorCodeAsync()).ShouldBe("JoinRequest.NotFound");

        (await owner.Client.GetAsync($"/api/v1/openings/{Guid.NewGuid()}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await owner.Client.GetAsync($"/api/v1/teams/{Guid.NewGuid()}/openings")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await owner.Client.PostAsync($"/api/v1/openings/requests/{Guid.NewGuid()}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }
}

internal static class OpeningsScenario
{
    private sealed record IdResponse(Guid Id);

    public static object Body(Guid[] skillIds, int seats = 2, string title = "Flutter Developer", DateTimeOffset? closesAt = null) =>
        new { title, description = "Build the mobile app", seats, skillIds, closesAt };

    public static async Task<Guid> CreateSkill(FreeqyApiFactory factory)
    {
        var admin = await factory.CreateAdminClientAsync();
        var response = await admin.PostJsonAsync("/api/v1/catalog/skills", new { name = $"Skill {Guid.NewGuid():N}" });
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.ReadAsync<IdResponse>()).Id;
    }

    public static async Task<Guid> CreateForProject(TestAccount user, Guid projectId, object body)
    {
        var response = await user.Client.PostJsonAsync($"/api/v1/projects/{projectId}/openings", body);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.ReadAsync<IdResponse>()).Id;
    }

    public static async Task<Guid> CreateForTeam(TestAccount user, Guid teamId, object body)
    {
        var response = await user.Client.PostJsonAsync($"/api/v1/teams/{teamId}/openings", body);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.ReadAsync<IdResponse>()).Id;
    }

    public static async Task<Guid> Apply(TestAccount user, Guid openingId, string? message = null)
    {
        var response = await user.Client.PostJsonAsync($"/api/v1/openings/{openingId}/requests", new { message });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.ReadAsync<IdResponse>()).Id;
    }

    public static async Task<OpeningDetailsResponse> Get(TestAccount user, Guid openingId) =>
        await (await user.Client.GetAsync($"/api/v1/openings/{openingId}")).ReadAsync<OpeningDetailsResponse>();

    public static async Task<PagedResponse<OpeningSummaryResponse>> ProjectOpenings(TestAccount user, Guid projectId, string query = "") =>
        await (await user.Client.GetAsync($"/api/v1/projects/{projectId}/openings?{query}")).ReadAsync<PagedResponse<OpeningSummaryResponse>>();

    public static async Task<PagedResponse<JoinRequestResponse>> Requests(TestAccount user, Guid openingId) =>
        await (await user.Client.GetAsync($"/api/v1/openings/{openingId}/requests")).ReadAsync<PagedResponse<JoinRequestResponse>>();

    public static async Task<PagedResponse<JoinRequestResponse>> Mine(TestAccount user) =>
        await (await user.Client.GetAsync("/api/v1/openings/requests/mine?pageSize=100")).ReadAsync<PagedResponse<JoinRequestResponse>>();
}
