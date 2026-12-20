using System.Net;
using Freeqy.Api.IntegrationTests.Infrastructure;
using Freeqy.Api.IntegrationTests.Messaging;
using Freeqy.Api.IntegrationTests.Milestones;
using Freeqy.Api.IntegrationTests.Notifications;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Endorsements;
using Freeqy.Application.Features.Portfolios;
using Freeqy.Application.Features.Users;
using Freeqy.Domain.Endorsements;
using Freeqy.Domain.Notifications;

namespace Freeqy.Api.IntegrationTests.Endorsements;

[Collection(ApiCollection.Name)]
public sealed class EndorsementEndpointsTests(FreeqyApiFactory factory)
{
    private const string Text = "Built the whole payment flow and kept the team on track.";

    // ---------- Happy paths ----------

    [Fact]
    public async Task A_lead_endorses_a_member_who_accepts_and_it_shows_on_the_portfolio()
    {
        var owner = await factory.CreateUserAsync("Omar", "Owner");
        var member = await factory.CreateUserAsync("Mona", "Member");
        var skill = await Phase3Scenario.CreateCatalogItem(factory, "skills");
        var projectId = await Phase3Scenario.CreateProject(factory, owner, status: "Active");
        await MessagingScenario.JoinProject(owner, projectId, member);

        var endorsementId = await Phase3Scenario.Endorse(owner, projectId, member, Text, skill);

        var notification = (await NotificationsScenario.List(member)).Items.First();
        (notification.Type, notification.EndorsementId, notification.ProjectId).ShouldBe((NotificationType.EndorsementReceived, endorsementId, projectId));

        // Pending: only the two people see it
        (await Portfolio(member)).Endorsements.ShouldBeEmpty();
        var received = await Received(member);
        var pending = received.Items.ShouldHaveSingleItem();
        (pending.Id, pending.Status, pending.AuthorRole, pending.Author.UserId, pending.EndorsedUser.UserId)
            .ShouldBe((endorsementId, EndorsementStatus.Pending, EndorserRole.Owner, owner.Id, member.Id));
        pending.Skills.ShouldHaveSingleItem().SkillId.ShouldBe(skill);
        (await Written(owner)).Items.ShouldHaveSingleItem().Id.ShouldBe(endorsementId);

        (await member.Client.PostAsync($"/api/v1/endorsements/{endorsementId}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await NotificationsScenario.List(owner)).Items.First().Type.ShouldBe(NotificationType.EndorsementAccepted);

        var response = await factory.CreateClient().GetAsync($"/api/v1/portfolio/{member.UserName}");
        var raw = await response.Content.ReadAsStringAsync();
        raw.ShouldNotContain(owner.Email, Case.Insensitive);
        raw.ShouldNotContain("phone", Case.Insensitive);
        var portfolio = await response.ReadAsync<PortfolioResponse>();
        var shown = portfolio.Endorsements.ShouldHaveSingleItem();
        (shown.Id, shown.Author.UserId, shown.Author.FirstName, shown.AuthorRole, shown.Text, shown.IsHidden)
            .ShouldBe((endorsementId, owner.Id, "Omar", EndorserRole.Owner, Text, false));
        portfolio.Projects.ShouldHaveSingleItem().Endorsements.ShouldHaveSingleItem().Id.ShouldBe(endorsementId);
        portfolio.Totals.Endorsements.ShouldBe(1);

        (await Profile(member)).EndorsementCount.ShouldBe(1);
    }

    [Fact]
    public async Task A_supervisor_endorses_a_former_member()
    {
        var owner = await factory.CreateUserAsync();
        var supervisor = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var projectId = await Phase3Scenario.CreateProject(factory, owner, type: "Graduation", status: "Active");
        var invitationId = await MilestonesScenario.Invite(owner, projectId, supervisor.Email);
        (await supervisor.Client.PostAsync($"/api/v1/supervisor-invitations/{invitationId}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await MessagingScenario.JoinProject(owner, projectId, member);
        (await member.Client.PostAsync($"/api/v1/projects/{projectId}/leave", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var endorsementId = await Phase3Scenario.Endorse(supervisor, projectId, member, Text);

        (await Get(member, endorsementId)).AuthorRole.ShouldBe(EndorserRole.Supervisor);
    }

    [Fact]
    public async Task Editing_sends_it_back_for_approval_and_hiding_keeps_it_off_the_portfolio()
    {
        var owner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var projectId = await Phase3Scenario.CreateProject(factory, owner, status: "Completed", join: member);
        var endorsementId = await Phase3Scenario.Endorse(owner, projectId, member, Text);
        await Accept(member, endorsementId);

        // The endorsed user can't rewrite it
        var foreign = await member.Client.PutJsonAsync($"/api/v1/endorsements/{endorsementId}", new { text = Text });
        foreign.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await foreign.ErrorCodeAsync()).ShouldBe("Endorsement.NotAuthor");

        const string rewritten = "Rewritten: also mentored two juniors through their first PRs.";
        (await owner.Client.PutJsonAsync($"/api/v1/endorsements/{endorsementId}", new { text = rewritten })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var edited = await Get(member, endorsementId);
        (edited.Status, edited.Text, edited.UpdatedAt.HasValue).ShouldBe((EndorsementStatus.Pending, rewritten, true));
        (await Portfolio(member)).Endorsements.ShouldBeEmpty();
        (await NotificationsScenario.List(member)).Items.First().Body.ShouldContain("updated");

        await Accept(member, endorsementId);
        (await member.Client.PutAsync($"/api/v1/endorsements/{endorsementId}/hidden", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await member.Client.PutAsync($"/api/v1/endorsements/{endorsementId}/hidden", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await Portfolio(member)).Endorsements.ShouldBeEmpty();
        (await Profile(member)).EndorsementCount.ShouldBe(0);
        var mine = await (await member.Client.GetAsync("/api/v1/users/me/portfolio")).ReadAsync<PortfolioResponse>();
        mine.Endorsements.ShouldHaveSingleItem().IsHidden.ShouldBeTrue();
        mine.Totals.Endorsements.ShouldBe(0);

        (await member.Client.DeleteAsync($"/api/v1/endorsements/{endorsementId}/hidden")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await Portfolio(member)).Endorsements.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Declined_and_deleted_endorsements_never_show()
    {
        var owner = await factory.CreateUserAsync();
        var lead = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var projectId = await Phase3Scenario.CreateProject(factory, owner, status: "Active", join: member);
        await MessagingScenario.JoinProject(owner, projectId, lead, "Lead");

        var declinedId = await Phase3Scenario.Endorse(lead, projectId, member, Text);
        (await member.Client.PostAsync($"/api/v1/endorsements/{declinedId}/decline", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var again = await member.Client.PostAsync($"/api/v1/endorsements/{declinedId}/accept", null);
        again.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await again.ErrorCodeAsync()).ShouldBe("Endorsement.NotPending");
        var hideDeclined = await member.Client.PutAsync($"/api/v1/endorsements/{declinedId}/hidden", null);
        (await hideDeclined.ErrorCodeAsync()).ShouldBe("Endorsement.NotAccepted");

        var deletedId = await Phase3Scenario.Endorse(owner, projectId, member, Text);
        await Accept(member, deletedId);
        (await member.Client.DeleteAsync($"/api/v1/endorsements/{deletedId}")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await owner.Client.DeleteAsync($"/api/v1/endorsements/{deletedId}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await member.Client.GetAsync($"/api/v1/endorsements/{deletedId}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        (await Portfolio(member)).Endorsements.ShouldBeEmpty();
        (await Received(member, "status=Declined")).Items.ShouldHaveSingleItem().Id.ShouldBe(declinedId);
    }

    [Fact]
    public async Task Merging_a_skill_moves_it_on_endorsements()
    {
        var owner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var duplicate = await Phase3Scenario.CreateCatalogItem(factory, "skills");
        var target = await Phase3Scenario.CreateCatalogItem(factory, "skills");
        var projectId = await Phase3Scenario.CreateProject(factory, owner, status: "Active", join: member);
        var endorsementId = await Phase3Scenario.Endorse(owner, projectId, member, Text, duplicate);

        var admin = await factory.CreateAdminClientAsync();
        (await admin.PostJsonAsync($"/api/v1/catalog/skills/{duplicate}/merge", new { targetSkillId = target }))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        (await Get(member, endorsementId)).Skills.ShouldHaveSingleItem().SkillId.ShouldBe(target);
    }

    // ---------- What never shows ----------

    [Fact]
    public async Task Endorsements_on_private_projects_never_show_publicly()
    {
        var owner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var projectId = await Phase3Scenario.CreateProject(factory, owner, visibility: "Private", status: "Active", join: member);
        var endorsementId = await Phase3Scenario.Endorse(owner, projectId, member, Text);
        await Accept(member, endorsementId);

        var raw = await (await factory.CreateClient().GetAsync($"/api/v1/portfolio/{member.UserName}")).Content.ReadAsStringAsync();
        raw.ShouldNotContain(endorsementId.ToString());
        raw.ShouldNotContain(projectId.ToString());
        (await Profile(member)).EndorsementCount.ShouldBe(0);

        // The two people still see it
        (await Received(member)).Items.ShouldHaveSingleItem().Id.ShouldBe(endorsementId);
        (await Get(owner, endorsementId)).Status.ShouldBe(EndorsementStatus.Accepted);
    }

    [Fact]
    public async Task A_blocked_writer_and_a_private_portfolio_hide_endorsements()
    {
        var owner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var projectId = await Phase3Scenario.CreateProject(factory, owner, status: "Active", join: member);
        var endorsementId = await Phase3Scenario.Endorse(owner, projectId, member, Text);
        await Accept(member, endorsementId);

        (await member.Client.PutJsonAsync("/api/v1/users/me/portfolio/visibility", new { isPrivate = true })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await Profile(member)).EndorsementCount.ShouldBe(0);
        (await member.Client.PutJsonAsync("/api/v1/users/me/portfolio/visibility", new { isPrivate = false })).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var admin = await factory.CreateAdminClientAsync();
        (await admin.PostJsonAsync($"/api/v1/users/{owner.Id}/block", new { reason = "Spam" })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await Portfolio(member)).Endorsements.ShouldBeEmpty();
        (await Profile(member)).EndorsementCount.ShouldBe(0);

        (await admin.PostAsync($"/api/v1/users/{owner.Id}/unblock", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await Portfolio(member)).Endorsements.ShouldHaveSingleItem().Id.ShouldBe(endorsementId);
    }

    // ---------- Rules and access ----------

    [Fact]
    public async Task Only_managers_and_supervisors_endorse_members_of_eligible_projects()
    {
        var owner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var other = await factory.CreateUserAsync();
        var outsider = await factory.CreateUserAsync();
        var projectId = await Phase3Scenario.CreateProject(factory, owner, status: "Active", join: member);
        await MessagingScenario.JoinProject(owner, projectId, other);
        var privateId = await Phase3Scenario.CreateProject(factory, owner, visibility: "Private", status: "Active", join: member);
        var planningId = await Phase3Scenario.CreateProject(factory, owner, join: member);

        await Expect(member, projectId, other, HttpStatusCode.Forbidden, "Endorsement.NotAllowed");
        await Expect(outsider, projectId, member, HttpStatusCode.Forbidden, "Endorsement.NotAllowed");
        await Expect(outsider, privateId, member, HttpStatusCode.NotFound, "Project.NotFound");
        await Expect(owner, Guid.NewGuid(), member, HttpStatusCode.NotFound, "Project.NotFound");
        await Expect(owner, projectId, owner, HttpStatusCode.BadRequest, "Endorsement.CannotEndorseSelf");
        await Expect(owner, projectId, outsider, HttpStatusCode.NotFound, "Endorsement.MemberNotFound");
        await Expect(owner, planningId, member, HttpStatusCode.Conflict, "Endorsement.ProjectNotEligible");

        await Phase3Scenario.Endorse(owner, projectId, member, Text);
        await Expect(owner, projectId, member, HttpStatusCode.Conflict, "Endorsement.AlreadyExists");

        var tooShort = await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/endorsements", new { endorsedUserId = other.Id, text = "Great!" });
        tooShort.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var unknownSkill = await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/endorsements",
            new { endorsedUserId = other.Id, text = Text, skillIds = new[] { Guid.NewGuid() } });
        (await unknownSkill.ErrorCodeAsync()).ShouldBe("Endorsement.SkillNotFound");
        var tooMany = await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/endorsements",
            new { endorsedUserId = other.Id, text = Text, skillIds = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() } });
        tooMany.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Anyone_else_gets_404_on_an_endorsement()
    {
        var owner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var stranger = await factory.CreateUserAsync();
        var projectId = await Phase3Scenario.CreateProject(factory, owner, status: "Active", join: member);
        var endorsementId = await Phase3Scenario.Endorse(owner, projectId, member, Text);

        (await stranger.Client.GetAsync($"/api/v1/endorsements/{endorsementId}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await stranger.Client.PostAsync($"/api/v1/endorsements/{endorsementId}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await stranger.Client.DeleteAsync($"/api/v1/endorsements/{endorsementId}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await owner.Client.PostAsync($"/api/v1/endorsements/{endorsementId}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        // A deleted project takes its endorsements out of reach
        (await owner.Client.DeleteAsync($"/api/v1/projects/{projectId}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await member.Client.GetAsync($"/api/v1/endorsements/{endorsementId}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await Received(member)).Items.ShouldBeEmpty();
    }

    [Fact]
    public async Task Endorsement_routes_need_a_signed_in_user()
    {
        var anonymous = factory.CreateClient();
        var id = Guid.NewGuid();
        (await anonymous.PostJsonAsync($"/api/v1/projects/{id}/endorsements", new { endorsedUserId = id, text = Text })).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync("/api/v1/endorsements/received")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync("/api/v1/endorsements/written")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync($"/api/v1/endorsements/{id}")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.PostAsync($"/api/v1/endorsements/{id}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.PutAsync($"/api/v1/endorsements/{id}/hidden", null)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.DeleteAsync($"/api/v1/endorsements/{id}")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    // ---------- Helpers ----------

    private static async Task Expect(TestAccount writer, Guid projectId, TestAccount endorsed, HttpStatusCode status, string code)
    {
        var response = await writer.Client.PostJsonAsync($"/api/v1/projects/{projectId}/endorsements", new { endorsedUserId = endorsed.Id, text = Text });
        response.StatusCode.ShouldBe(status, await response.Content.ReadAsStringAsync());
        (await response.ErrorCodeAsync()).ShouldBe(code);
    }

    private static async Task Accept(TestAccount user, Guid endorsementId) =>
        (await user.Client.PostAsync($"/api/v1/endorsements/{endorsementId}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

    private static async Task<EndorsementResponse> Get(TestAccount user, Guid endorsementId) =>
        await (await user.Client.GetAsync($"/api/v1/endorsements/{endorsementId}")).ReadAsync<EndorsementResponse>();

    private static async Task<PagedResponse<EndorsementResponse>> Received(TestAccount user, string query = "") =>
        await (await user.Client.GetAsync($"/api/v1/endorsements/received?{query}")).ReadAsync<PagedResponse<EndorsementResponse>>();

    private static async Task<PagedResponse<EndorsementResponse>> Written(TestAccount user) =>
        await (await user.Client.GetAsync("/api/v1/endorsements/written")).ReadAsync<PagedResponse<EndorsementResponse>>();

    private async Task<PortfolioResponse> Portfolio(TestAccount user) =>
        await (await factory.CreateClient().GetAsync($"/api/v1/portfolio/{user.UserName}")).ReadAsync<PortfolioResponse>();

    private async Task<PublicProfileResponse> Profile(TestAccount user) =>
        await (await factory.CreateClient().GetAsync($"/api/v1/users/by-username/{user.UserName}")).ReadAsync<PublicProfileResponse>();
}

/// <summary>Setup shared by the Phase 3.2 tests.</summary>
internal static class Phase3Scenario
{
    private sealed record IdResponse(Guid Id);

    public static async Task<Guid> CreateCatalogItem(FreeqyApiFactory factory, string list)
    {
        var admin = await factory.CreateAdminClientAsync();
        var response = await admin.PostJsonAsync($"/api/v1/catalog/{list}", new { name = $"{list} {Guid.NewGuid():N}"[..30] });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.ReadAsync<IdResponse>()).Id;
    }

    public static async Task<Guid> CreateProject(
        FreeqyApiFactory factory, TestAccount owner, string visibility = "Public", string type = "Personal", string? status = null,
        Guid[]? technologyIds = null, TestAccount? join = null)
    {
        var response = await owner.Client.PostJsonAsync("/api/v1/projects", new
        {
            name = $"Project {Guid.NewGuid():N}"[..20],
            visibility,
            type,
            categoryId = await CreateCatalogItem(factory, "categories"),
            technologyIds = technologyIds ?? []
        });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var id = (await response.ReadAsync<IdResponse>()).Id;
        if (join is not null)
            await MessagingScenario.JoinProject(owner, id, join);
        if (status is not null)
            await SetStatus(owner, id, status);
        return id;
    }

    public static async Task SetStatus(TestAccount user, Guid projectId, string status) =>
        (await user.Client.PutJsonAsync($"/api/v1/projects/{projectId}/status", new { status })).StatusCode.ShouldBe(HttpStatusCode.NoContent);

    public static async Task<Guid> Endorse(TestAccount writer, Guid projectId, TestAccount endorsed, string text, params Guid[] skillIds)
    {
        var response = await writer.Client.PostJsonAsync($"/api/v1/projects/{projectId}/endorsements",
            new { endorsedUserId = endorsed.Id, text, skillIds });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.ReadAsync<IdResponse>()).Id;
    }
}
