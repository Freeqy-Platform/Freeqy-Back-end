using System.Net;
using Freeqy.Api.IntegrationTests.Infrastructure;
using Freeqy.Api.IntegrationTests.Messaging;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Notifications;
using Freeqy.Domain.Notifications;
using Freeqy.Infrastructure.Persistence;
using Mediator;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Freeqy.Api.IntegrationTests.Notifications;

[Collection(ApiCollection.Name)]
public sealed class NotificationsEndpointsTests(FreeqyApiFactory factory)
{
    private readonly MessagingScenario _s = new(factory);

    // ---------- Sources ----------

    [Fact]
    public async Task Team_invitation_notifies_the_invitee_and_acceptance_the_inviter()
    {
        var owner = await factory.CreateUserAsync("Omar", "Said");
        var mona = await factory.CreateUserAsync("Mona", "Adel");
        var teamId = await MessagingScenario.CreateTeam(owner);

        var invitationId = await NotificationsScenario.InviteToTeam(owner, teamId, mona);

        var received = (await NotificationsScenario.List(mona)).Items.ShouldHaveSingleItem();
        received.Type.ShouldBe(NotificationType.TeamInvitationReceived);
        received.TeamId.ShouldBe(teamId);
        received.InvitationId.ShouldBe(invitationId);
        received.Actor!.UserId.ShouldBe(owner.Id);
        received.Body.ShouldStartWith("Omar Said invited you to join the team");
        received.IsRead.ShouldBeFalse();
        (await NotificationsScenario.UnreadCount(mona)).ShouldBe(1);

        (await mona.Client.PostAsync($"/api/v1/teams/invitations/{invitationId}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.OK);

        // The inviter hears about the acceptance once, not also as a "member joined"
        var accepted = (await NotificationsScenario.List(owner)).Items.ShouldHaveSingleItem();
        accepted.Type.ShouldBe(NotificationType.InvitationAccepted);
        accepted.Actor!.UserId.ShouldBe(mona.Id);
        accepted.Body.ShouldStartWith("Mona Adel accepted your invitation");
    }

    [Fact]
    public async Task Other_managers_hear_that_someone_joined()
    {
        var owner = await factory.CreateUserAsync();
        var admin = await factory.CreateUserAsync();
        var carol = await factory.CreateUserAsync();
        var teamId = await MessagingScenario.CreateTeam(owner);
        await MessagingScenario.JoinTeam(owner, teamId, admin, "Admin");

        var invitationId = await NotificationsScenario.InviteToTeam(admin, teamId, carol);
        (await carol.Client.PostAsync($"/api/v1/teams/invitations/{invitationId}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await NotificationsScenario.Types(admin)).ShouldBe([NotificationType.InvitationAccepted, NotificationType.TeamInvitationReceived]);
        (await NotificationsScenario.Types(owner)).ShouldBe([NotificationType.TeamMemberJoined, NotificationType.InvitationAccepted]);
        (await NotificationsScenario.Types(carol)).ShouldBe([NotificationType.TeamInvitationReceived]);
    }

    [Fact]
    public async Task Project_invitations_joins_and_declines()
    {
        var owner = await factory.CreateUserAsync();
        var lead = await factory.CreateUserAsync();
        var mona = await factory.CreateUserAsync();
        var sami = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        await MessagingScenario.JoinProject(owner, projectId, lead, "Lead");

        var monaInvitation = await NotificationsScenario.InviteToProject(lead, projectId, mona);
        var samiInvitation = await NotificationsScenario.InviteToProject(lead, projectId, sami);
        (await NotificationsScenario.Types(mona)).ShouldBe([NotificationType.ProjectInvitationReceived]);

        (await mona.Client.PostAsync($"/api/v1/projects/invitations/{monaInvitation}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await sami.Client.PostAsync($"/api/v1/projects/invitations/{samiInvitation}/decline", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await NotificationsScenario.Types(lead)).ShouldBe(
            [NotificationType.InvitationDeclined, NotificationType.InvitationAccepted, NotificationType.ProjectInvitationReceived]);
        (await NotificationsScenario.Types(owner)).ShouldBe([NotificationType.ProjectMemberJoined, NotificationType.InvitationAccepted]);
        (await NotificationsScenario.List(lead)).Items[0].Actor!.UserId.ShouldBe(sami.Id);
    }

    [Fact]
    public async Task Team_role_changes_removals_and_deletion()
    {
        var owner = await factory.CreateUserAsync();
        var mona = await factory.CreateUserAsync();
        var carol = await factory.CreateUserAsync();
        var leaver = await factory.CreateUserAsync();
        var teamId = await MessagingScenario.CreateTeam(owner);
        await MessagingScenario.JoinTeam(owner, teamId, mona, "Member");
        await MessagingScenario.JoinTeam(owner, teamId, carol, "Member");
        await MessagingScenario.JoinTeam(owner, teamId, leaver, "Member");
        await NotificationsScenario.ClearAll(owner, mona, carol, leaver);

        (await owner.Client.PutJsonAsync($"/api/v1/teams/{teamId}/members/{mona.Id}/role", new { role = "Admin" })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await owner.Client.DeleteAsync($"/api/v1/teams/{teamId}/members/{mona.Id}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await leaver.Client.PostAsync($"/api/v1/teams/{teamId}/leave", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await owner.Client.DeleteAsync($"/api/v1/teams/{teamId}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var mine = (await NotificationsScenario.List(mona)).Items;
        mine.Select(n => n.Type).ShouldBe([NotificationType.RemovedFromTeam, NotificationType.TeamRoleChanged]);
        mine[1].Body.ShouldContain("is now Admin");

        (await NotificationsScenario.Types(carol)).ShouldBe([NotificationType.TeamDeleted]);
        (await NotificationsScenario.Types(leaver)).ShouldBeEmpty();
        (await NotificationsScenario.Types(owner)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Project_role_changes_moves_removals_and_deletion()
    {
        var owner = await factory.CreateUserAsync();
        var mona = await factory.CreateUserAsync();
        var carol = await factory.CreateUserAsync();
        var teamAdmin = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        var teamId = await MessagingScenario.CreateTeam(owner);
        await MessagingScenario.JoinTeam(owner, teamId, teamAdmin, "Admin");
        await MessagingScenario.JoinProject(owner, projectId, mona);
        await MessagingScenario.JoinProject(owner, projectId, carol);
        await NotificationsScenario.ClearAll(owner, mona, carol, teamAdmin);

        (await owner.Client.PutJsonAsync($"/api/v1/projects/{projectId}/members/{mona.Id}/role", new { role = "Lead" })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/move-to-team", new { teamId })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await mona.Client.DeleteAsync($"/api/v1/projects/{projectId}/members/{carol.Id}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await teamAdmin.Client.DeleteAsync($"/api/v1/projects/{projectId}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await NotificationsScenario.Types(mona)).ShouldBe(
            [NotificationType.ProjectDeleted, NotificationType.ProjectMovedToTeam, NotificationType.ProjectRoleChanged]);
        (await NotificationsScenario.Types(carol)).ShouldBe([NotificationType.RemovedFromProject, NotificationType.ProjectMovedToTeam]);
        (await NotificationsScenario.Types(teamAdmin)).ShouldBe([NotificationType.ProjectMovedToTeam]);
        // The owner moved it (no notification) and is a team Owner when it is deleted
        (await NotificationsScenario.Types(owner)).ShouldBe([NotificationType.ProjectDeleted]);
    }

    [Fact]
    public async Task New_messages_share_one_notification_per_conversation_until_read()
    {
        var ali = await factory.CreateUserAsync("Ali", "Hassan");
        var mona = await factory.CreateUserAsync("Mona", "Adel");
        var conversationId = await MessagingScenario.StartDm(ali, mona);

        await MessagingScenario.Post(ali, conversationId, "one");
        await MessagingScenario.Post(ali, conversationId, "two");
        await MessagingScenario.Post(ali, conversationId, "three");

        var notification = (await NotificationsScenario.List(mona)).Items.ShouldHaveSingleItem();
        notification.Type.ShouldBe(NotificationType.NewMessage);
        notification.ConversationId.ShouldBe(conversationId);
        notification.Title.ShouldBe("Ali Hassan");
        notification.Body.ShouldBe("three");
        notification.Count.ShouldBe(3);
        (await NotificationsScenario.Types(ali)).ShouldBeEmpty();

        // Reading the conversation reads its notification
        (await mona.Client.PostAsync($"/api/v1/conversations/{conversationId}/read", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await NotificationsScenario.UnreadCount(mona)).ShouldBe(0);

        await MessagingScenario.Post(ali, conversationId, "four");
        var list = (await NotificationsScenario.List(mona)).Items;
        list.Count.ShouldBe(2);
        list[0].Count.ShouldBe(1);
        list[0].IsRead.ShouldBeFalse();
        list[1].IsRead.ShouldBeTrue();
    }

    [Fact]
    public async Task Group_messages_notify_every_active_participant()
    {
        var owner = await factory.CreateUserAsync("Omar", "Said");
        var mona = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        await MessagingScenario.JoinProject(owner, projectId, mona);
        await NotificationsScenario.ClearAll(owner, mona);
        var general = (await MessagingScenario.Channels(owner, projectId)).Single(c => c.IsGeneral).Id;

        await MessagingScenario.Post(owner, general, "hello team");

        var notification = (await NotificationsScenario.List(mona)).Items.ShouldHaveSingleItem();
        notification.Title.ShouldEndWith("#general");
        notification.Body.ShouldBe("Omar: hello team");
        notification.ProjectId.ShouldBe(projectId);
    }

    // ---------- Preferences ----------

    [Fact]
    public async Task Turned_off_types_are_not_created()
    {
        var ali = await factory.CreateUserAsync();
        var mona = await factory.CreateUserAsync();

        var defaults = await NotificationsScenario.Preferences(mona);
        defaults.Count.ShouldBe(NotificationTypes.All.Count);
        defaults.ShouldAllBe(p => p.Enabled);
        defaults.Single(p => p.Type == NotificationType.TeamInvitationReceived).CanBeDisabled.ShouldBeFalse();

        var updated = await (await mona.Client.PutJsonAsync("/api/v1/notifications/preferences",
                new { preferences = new[] { new { type = "NewMessage", enabled = false } } }))
            .ReadAsync<List<NotificationPreferenceResponse>>();
        updated.Single(p => p.Type == NotificationType.NewMessage).Enabled.ShouldBeFalse();

        var conversationId = await MessagingScenario.StartDm(ali, mona);
        await MessagingScenario.Post(ali, conversationId, "you won't hear this");
        (await NotificationsScenario.Types(mona)).ShouldBeEmpty();

        // And back on
        (await mona.Client.PutJsonAsync("/api/v1/notifications/preferences",
            new { preferences = new[] { new { type = "NewMessage", enabled = true } } })).StatusCode.ShouldBe(HttpStatusCode.OK);
        await MessagingScenario.Post(ali, conversationId, "now you will");
        (await NotificationsScenario.Types(mona)).ShouldBe([NotificationType.NewMessage]);
    }

    [Fact]
    public async Task Invitations_cannot_be_turned_off()
    {
        var mona = await factory.CreateUserAsync();

        var response = await mona.Client.PutJsonAsync("/api/v1/notifications/preferences", new
        {
            preferences = new object[]
            {
                new { type = "NewMessage", enabled = false },
                new { type = "TeamInvitationReceived", enabled = false }
            }
        });

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await response.ErrorCodeAsync()).ShouldBe("Notification.CannotDisable");
        (await NotificationsScenario.Preferences(mona)).ShouldAllBe(p => p.Enabled);

        (await mona.Client.PutJsonAsync("/api/v1/notifications/preferences", new { preferences = Array.Empty<object>() }))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    // ---------- Read / delete ----------

    [Fact]
    public async Task Mark_read_one_or_all_and_page()
    {
        var mona = await factory.CreateUserAsync();
        await NotificationsScenario.InvitationsFrom3Teams(factory, mona);

        var page = await NotificationsScenario.List(mona, "pageSize=2");
        page.Items.Count.ShouldBe(2);
        page.TotalCount.ShouldBe(3);
        page.HasNextPage.ShouldBeTrue();

        (await mona.Client.PostAsync($"/api/v1/notifications/{page.Items[0].Id}/read", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await mona.Client.PostAsync($"/api/v1/notifications/{page.Items[0].Id}/read", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await NotificationsScenario.UnreadCount(mona)).ShouldBe(2);
        (await NotificationsScenario.List(mona, "unreadOnly=true")).TotalCount.ShouldBe(2);

        (await mona.Client.PostAsync("/api/v1/notifications/read-all", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await NotificationsScenario.UnreadCount(mona)).ShouldBe(0);
        (await NotificationsScenario.List(mona)).Items.ShouldAllBe(n => n.IsRead && n.ReadAt != null);
    }

    [Fact]
    public async Task Delete_one_read_ones_or_all()
    {
        var mona = await factory.CreateUserAsync();
        await NotificationsScenario.InvitationsFrom3Teams(factory, mona);
        var items = (await NotificationsScenario.List(mona)).Items;

        (await mona.Client.DeleteAsync($"/api/v1/notifications/{items[0].Id}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await mona.Client.PostAsync($"/api/v1/notifications/{items[1].Id}/read", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        // Without all=true only read ones go
        (await mona.Client.DeleteAsync("/api/v1/notifications")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await NotificationsScenario.List(mona)).Items.ShouldHaveSingleItem().Id.ShouldBe(items[2].Id);

        (await mona.Client.DeleteAsync("/api/v1/notifications?all=true")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await NotificationsScenario.List(mona)).TotalCount.ShouldBe(0);
    }

    [Fact]
    public async Task Someone_elses_notification_is_not_found()
    {
        var owner = await factory.CreateUserAsync();
        var mona = await factory.CreateUserAsync();
        var other = await factory.CreateUserAsync();
        await NotificationsScenario.InviteToTeam(owner, await MessagingScenario.CreateTeam(owner), mona);
        var id = (await NotificationsScenario.List(mona)).Items.Single().Id;

        var read = await other.Client.PostAsync($"/api/v1/notifications/{id}/read", null);
        read.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await read.ErrorCodeAsync()).ShouldBe("Notification.NotFound");
        (await other.Client.DeleteAsync($"/api/v1/notifications/{id}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await other.Client.PostAsync($"/api/v1/notifications/{Guid.NewGuid()}/read", null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // Bulk actions only touch the caller's own
        (await other.Client.PostAsync("/api/v1/notifications/read-all", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await other.Client.DeleteAsync("/api/v1/notifications?all=true")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var still = (await NotificationsScenario.List(mona)).Items.ShouldHaveSingleItem();
        still.IsRead.ShouldBeFalse();
    }

    [Fact]
    public async Task Notifications_require_sign_in()
    {
        var anonymous = factory.CreateClient();
        var id = Guid.NewGuid();

        (await anonymous.GetAsync("/api/v1/notifications")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync("/api/v1/notifications/unread-count")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.PostAsync($"/api/v1/notifications/{id}/read", null)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.PostAsync("/api/v1/notifications/read-all", null)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.DeleteAsync($"/api/v1/notifications/{id}")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.DeleteAsync("/api/v1/notifications")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync("/api/v1/notifications/preferences")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.PutJsonAsync("/api/v1/notifications/preferences", new { preferences = Array.Empty<object>() }))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    // ---------- Cleanup ----------

    [Fact]
    public async Task Cleanup_deletes_old_read_and_very_old_notifications()
    {
        var mona = await factory.CreateUserAsync();
        var now = DateTime.UtcNow;
        var content = new NotificationContent(NotificationType.InvitationAccepted, "Title", "Body");

        var fresh = Notification.Create(mona.Id, content, now);
        var readRecently = Notification.Create(mona.Id, content, now.AddDays(-40));
        readRecently.MarkRead(now.AddDays(-10));
        var readLongAgo = Notification.Create(mona.Id, content, now.AddDays(-40));
        readLongAgo.MarkRead(now.AddDays(-31));
        var veryOld = Notification.Create(mona.Id, content, now.AddDays(-91));

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.Notifications.AddRange(fresh, readRecently, readLongAgo, veryOld);
            await db.SaveChangesAsync();
        }

        using (var scope = factory.Services.CreateScope())
        {
            var deleted = await scope.ServiceProvider.GetRequiredService<ISender>().Send(new DeleteExpiredNotificationsCommand());
            deleted.Value.ShouldBeGreaterThanOrEqualTo(2);

            var left = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Notifications
                .Where(n => n.RecipientId == mona.Id)
                .Select(n => n.Id)
                .ToListAsync();
            left.ShouldBe([fresh.Id, readRecently.Id], ignoreOrder: true);
        }
    }
}

internal static class NotificationsScenario
{
    private sealed record IdResponse(Guid Id);

    public static async Task<Guid> InviteToTeam(TestAccount from, Guid teamId, TestAccount to, string role = "Member") =>
        (await (await from.Client.PostJsonAsync($"/api/v1/teams/{teamId}/invitations", new { userId = to.Id, role })).ReadAsync<IdResponse>()).Id;

    public static async Task<Guid> InviteToProject(TestAccount from, Guid projectId, TestAccount to, string role = "Member") =>
        (await (await from.Client.PostJsonAsync($"/api/v1/projects/{projectId}/invitations", new { userId = to.Id, role })).ReadAsync<IdResponse>()).Id;

    public static async Task InvitationsFrom3Teams(FreeqyApiFactory factory, TestAccount user)
    {
        for (var i = 0; i < 3; i++)
        {
            var owner = await factory.CreateUserAsync();
            await InviteToTeam(owner, await MessagingScenario.CreateTeam(owner), user);
        }
    }

    public static async Task<PagedResponse<NotificationResponse>> List(TestAccount user, string query = "") =>
        await (await user.Client.GetAsync($"/api/v1/notifications?{query}")).ReadAsync<PagedResponse<NotificationResponse>>();

    /// <summary>Latest first.</summary>
    public static async Task<List<NotificationType>> Types(TestAccount user) =>
        (await List(user)).Items.Select(n => n.Type).ToList();

    public static async Task<int> UnreadCount(TestAccount user) =>
        (await (await user.Client.GetAsync("/api/v1/notifications/unread-count")).ReadAsync<UnreadCountResponse>()).Count;

    public static async Task<List<NotificationPreferenceResponse>> Preferences(TestAccount user) =>
        await (await user.Client.GetAsync("/api/v1/notifications/preferences")).ReadAsync<List<NotificationPreferenceResponse>>();

    public static async Task ClearAll(params TestAccount[] users)
    {
        foreach (var user in users)
            (await user.Client.DeleteAsync("/api/v1/notifications?all=true")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }
}
