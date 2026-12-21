using System.Net;
using Freeqy.Api.IntegrationTests.Endorsements;
using Freeqy.Api.IntegrationTests.Infrastructure;
using Freeqy.Api.IntegrationTests.Messaging;
using Freeqy.Api.IntegrationTests.Notifications;
using Freeqy.Api.IntegrationTests.Openings;
using Freeqy.Application.Features.Endorsements;
using Freeqy.Application.Features.Projects;
using Freeqy.Application.Features.Teams;
using Freeqy.Domain.Endorsements;
using Freeqy.Domain.Notifications;
using Freeqy.Domain.Openings;

namespace Freeqy.Api.IntegrationTests.Moderation;

[Collection(ApiCollection.Name)]
public sealed class BlockEndpointsTests(FreeqyApiFactory factory)
{
    private const string Text = "Built the whole payment flow and kept the team on track.";

    // ---------- Block / unblock / list ----------

    [Fact]
    public async Task Blocking_lists_the_user_and_unblocking_removes_them_both_idempotent()
    {
        var me = await factory.CreateUserAsync();
        var other = await factory.CreateUserAsync("Bader", "Blocked");
        var second = await factory.CreateUserAsync();

        await BlockScenario.Block(me, other);
        await BlockScenario.Block(me, other); // again: nothing changes
        await BlockScenario.Block(me, second);

        var list = await BlockScenario.List(me);
        list.TotalCount.ShouldBe(2);
        list.Items.Select(b => b.UserId).ShouldBe([second.Id, other.Id]); // newest first
        var blocked = list.Items.Single(b => b.UserId == other.Id);
        (blocked.UserName, blocked.FirstName, blocked.LastName).ShouldBe((other.UserName, "Bader", "Blocked"));

        // Only the blocker sees it
        (await BlockScenario.List(other)).Items.ShouldBeEmpty();

        await BlockScenario.Unblock(me, other);
        await BlockScenario.Unblock(me, other); // not blocked any more: still 204
        (await BlockScenario.List(me)).Items.Select(b => b.UserId).ShouldBe([second.Id]);
    }

    [Fact]
    public async Task The_list_pages_and_never_shows_email_or_phone()
    {
        var me = await factory.CreateUserAsync();
        var a = await factory.CreateUserAsync();
        var b = await factory.CreateUserAsync();
        await BlockScenario.Block(me, a);
        await BlockScenario.Block(me, b);

        var page = await BlockScenario.List(me, "page=2&pageSize=1");
        (page.TotalCount, page.Page, page.PageSize).ShouldBe((2, 2, 1));
        page.Items.ShouldHaveSingleItem().UserId.ShouldBe(a.Id);

        var raw = await (await me.Client.GetAsync("/api/v1/users/me/blocks")).Content.ReadAsStringAsync();
        raw.ShouldNotContain(a.Email, Case.Insensitive);
        raw.ShouldNotContain(b.Email, Case.Insensitive);
        raw.ShouldNotContain("email", Case.Insensitive);
        raw.ShouldNotContain("phone", Case.Insensitive);

        (await me.Client.GetAsync("/api/v1/users/me/blocks?pageSize=1000")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Blocking_gives_400_for_self_and_404_for_unknown_or_admin_blocked_accounts()
    {
        var me = await factory.CreateUserAsync();

        var self = await me.Client.PutAsync($"/api/v1/users/me/blocks/{me.Id}", null);
        self.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await self.ErrorCodeAsync()).ShouldBe("UserBlock.CannotBlockSelf");

        var unknown = await me.Client.PutAsync($"/api/v1/users/me/blocks/{Guid.NewGuid()}", null);
        unknown.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await unknown.ErrorCodeAsync()).ShouldBe("User.NotFound");

        var suspended = await factory.CreateUserAsync();
        var admin = await factory.CreateAdminClientAsync();
        (await admin.PostJsonAsync($"/api/v1/users/{suspended.Id}/block", new { reason = "Spam" })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await me.Client.PutAsync($"/api/v1/users/me/blocks/{suspended.Id}", null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        (await BlockScenario.List(me)).Items.ShouldBeEmpty();
    }

    [Fact]
    public async Task Anonymous_callers_get_401()
    {
        var anonymous = factory.CreateClient();
        var id = Guid.NewGuid();

        (await anonymous.GetAsync("/api/v1/users/me/blocks")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.PutAsync($"/api/v1/users/me/blocks/{id}", null)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.DeleteAsync($"/api/v1/users/me/blocks/{id}")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    // ---------- Cleanup when a block is made ----------

    [Fact]
    public async Task Blocking_cancels_pending_invitations_both_ways_without_notifying()
    {
        var a = await factory.CreateUserAsync();
        var b = await factory.CreateUserAsync();
        var bystander = await factory.CreateUserAsync();

        var projectId = await Phase3Scenario.CreateProject(factory, a);
        await NotificationsScenario.InviteToProject(a, projectId, b);
        await NotificationsScenario.InviteToProject(a, projectId, bystander);
        var teamId = await MessagingScenario.CreateTeam(b);
        await NotificationsScenario.InviteToTeam(b, teamId, a);
        (await ProjectInvitations(b)).ShouldHaveSingleItem();
        (await TeamInvitations(a)).ShouldHaveSingleItem();
        var notificationsOfB = (await NotificationsScenario.List(b)).TotalCount;

        await BlockScenario.Block(a, b);

        (await ProjectInvitations(b)).ShouldBeEmpty();
        (await TeamInvitations(a)).ShouldBeEmpty();
        // Someone else's invitation to the same project is untouched
        (await ProjectInvitations(bystander)).ShouldHaveSingleItem().ProjectId.ShouldBe(projectId);
        (await NotificationsScenario.List(b)).TotalCount.ShouldBe(notificationsOfB);
    }

    [Fact]
    public async Task Blocking_quietly_rejects_the_blocked_users_join_request_on_an_opening_the_blocker_manages()
    {
        var a = await factory.CreateUserAsync();
        var b = await factory.CreateUserAsync();
        var other = await factory.CreateUserAsync();
        var skillId = await OpeningsScenario.CreateSkill(factory);
        var projectId = await Phase3Scenario.CreateProject(factory, a);
        var openingId = await OpeningsScenario.CreateForProject(a, projectId, OpeningsScenario.Body([skillId]));
        var requestId = await OpeningsScenario.Apply(b, openingId, "Pick me");
        var otherRequestId = await OpeningsScenario.Apply(other, openingId);

        await BlockScenario.Block(a, b);

        var mine = (await OpeningsScenario.Mine(b)).Items.ShouldHaveSingleItem();
        (mine.Id, mine.Status, mine.RejectionReason).ShouldBe((requestId, JoinRequestStatus.Rejected, (string?)null));
        (await NotificationsScenario.Types(b)).ShouldNotContain(NotificationType.JoinRequestRejected);
        (await OpeningsScenario.Mine(other)).Items.ShouldHaveSingleItem().Status.ShouldBe(JoinRequestStatus.Pending);
        otherRequestId.ShouldNotBe(Guid.Empty);
    }

    [Fact]
    public async Task Blocking_also_rejects_the_blockers_own_request_on_an_opening_the_blocked_user_manages()
    {
        var a = await factory.CreateUserAsync();
        var b = await factory.CreateUserAsync();
        var skillId = await OpeningsScenario.CreateSkill(factory);
        var teamId = await MessagingScenario.CreateTeam(b);
        var openingId = await OpeningsScenario.CreateForTeam(b, teamId, OpeningsScenario.Body([skillId]));
        await OpeningsScenario.Apply(a, openingId);

        await BlockScenario.Block(a, b);

        (await OpeningsScenario.Mine(a)).Items.ShouldHaveSingleItem().Status.ShouldBe(JoinRequestStatus.Rejected);
        (await NotificationsScenario.Types(a)).ShouldNotContain(NotificationType.JoinRequestRejected);
    }

    [Fact]
    public async Task Blocking_deletes_pending_endorsements_and_keeps_accepted_ones()
    {
        var a = await factory.CreateUserAsync();
        var b = await factory.CreateUserAsync();
        var acceptedProject = await Phase3Scenario.CreateProject(factory, a, status: "Active", join: b);
        var pendingProject = await Phase3Scenario.CreateProject(factory, a, status: "Active", join: b);
        var acceptedId = await Phase3Scenario.Endorse(a, acceptedProject, b, Text);
        (await b.Client.PostAsync($"/api/v1/endorsements/{acceptedId}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var pendingId = await Phase3Scenario.Endorse(a, pendingProject, b, Text);

        await BlockScenario.Block(a, b);

        (await a.Client.GetAsync($"/api/v1/endorsements/{pendingId}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await b.Client.GetAsync($"/api/v1/endorsements/{pendingId}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        foreach (var user in new[] { a, b })
        {
            var accepted = await (await user.Client.GetAsync($"/api/v1/endorsements/{acceptedId}")).ReadAsync<EndorsementResponse>();
            accepted.Status.ShouldBe(EndorsementStatus.Accepted);
        }

        // Shared memberships stay
        var project = await (await a.Client.GetAsync($"/api/v1/projects/{pendingProject}")).ReadAsync<ProjectDetailsResponse>();
        project.Members.Select(m => m.UserId).ShouldContain(b.Id);
    }

    private static async Task<List<ProjectInvitationResponse>> ProjectInvitations(TestAccount user) =>
        await (await user.Client.GetAsync("/api/v1/projects/invitations/mine")).ReadAsync<List<ProjectInvitationResponse>>();

    private static async Task<List<TeamInvitationResponse>> TeamInvitations(TestAccount user) =>
        await (await user.Client.GetAsync("/api/v1/teams/invitations/mine")).ReadAsync<List<TeamInvitationResponse>>();
}
