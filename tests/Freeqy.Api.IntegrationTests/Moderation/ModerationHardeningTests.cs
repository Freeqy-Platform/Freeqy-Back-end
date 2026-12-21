using System.Net;
using Freeqy.Api.IntegrationTests.Activities;
using Freeqy.Api.IntegrationTests.Admin;
using Freeqy.Api.IntegrationTests.Endorsements;
using Freeqy.Api.IntegrationTests.Infrastructure;
using Freeqy.Api.IntegrationTests.Messaging;
using Freeqy.Api.IntegrationTests.Notifications;
using Freeqy.Api.IntegrationTests.Openings;
using Freeqy.Domain.Moderation;
using Freeqy.Domain.Notifications;
using Freeqy.Domain.Showcases;
using Freeqy.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Freeqy.Api.IntegrationTests.Moderation;

/// <summary>Fixes from the Phase 3.3 review: showcase takedowns, what a suspension blocks, and block edge cases.</summary>
[Collection(ApiCollection.Name)]
public sealed class ModerationHardeningTests(FreeqyApiFactory factory)
{
    private const string EndorsementText = "Built the whole payment flow and kept the team on track.";

    private sealed record IdResponse(Guid Id);

    // ---------- Showcase removed by an admin ----------

    [Fact]
    public async Task A_removed_showcase_cannot_be_republished_until_an_admin_restores_it()
    {
        var admin = await factory.CreateAdminClientAsync();
        var owner = await factory.CreateUserAsync("Omar", "Owner");
        var reporter = await factory.CreateUserAsync();
        var projectId = await AdminScenario.LiveShowcase(factory, owner);

        var reportId = await AdminScenario.Report(reporter, "Showcase", projectId, "Scam");
        await AdminScenario.ResolveOk(admin, reportId, "RemoveContent");

        var stored = await Showcase(projectId);
        stored.IsPublished.ShouldBeFalse();
        stored.RemovedByAdminAt.ShouldNotBeNull();
        (await factory.CreateClient().GetAsync($"/api/v1/projects/{projectId}/showcase")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var publish = await owner.Client.PostAsync($"/api/v1/projects/{projectId}/showcase/publish", null);
        await publish.ShouldFail(HttpStatusCode.Conflict, "Showcase.RemovedByAdmin");
        (await Showcase(projectId)).IsPublished.ShouldBeFalse();

        // Only admins restore, and only existing projects
        (await owner.Client.PostAsync($"/api/v1/admin/projects/{projectId}/showcase/restore", null)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await admin.PostAsync($"/api/v1/admin/projects/{Guid.NewGuid()}/showcase/restore", null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        (await admin.PostAsync($"/api/v1/admin/projects/{projectId}/showcase/restore", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var restored = await Showcase(projectId);
        (restored.RemovedByAdminAt, restored.IsPublished).ShouldBe((null, false));

        (await owner.Client.PostAsync($"/api/v1/projects/{projectId}/showcase/publish", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await factory.CreateClient().GetAsync($"/api/v1/projects/{projectId}/showcase")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Restoring_a_showcase_needs_authentication()
    {
        (await factory.CreateClient().PostAsync($"/api/v1/admin/projects/{Guid.NewGuid()}/showcase/restore", null))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    // ---------- Message already deleted by its sender ----------

    [Fact]
    public async Task Removing_a_message_the_sender_already_deleted_closes_the_reports_without_notifying_the_sender()
    {
        var admin = await factory.CreateAdminClientAsync();
        var sender = await factory.CreateUserAsync("Sami", "Sender");
        var reporter = await factory.CreateUserAsync("Rana", "Reporter");
        var conversationId = await MessagingScenario.StartDm(sender, reporter);
        var message = await MessagingScenario.Post(sender, conversationId, "Buy cheap followers now");

        var reportId = await AdminScenario.Report(reporter, "Message", message.Id, "Spam");
        (await sender.Client.DeleteAsync($"/api/v1/conversations/{conversationId}/messages/{message.Id}")).IsSuccessStatusCode.ShouldBeTrue();

        await AdminScenario.ResolveOk(admin, reportId, "RemoveContent");

        var details = await AdminScenario.Details(admin, reportId);
        (details.Status, details.Action).ShouldBe((ReportStatus.Resolved, ReportAction.RemoveContent));
        (await NotificationsScenario.List(reporter)).Items.ShouldContain(n => n.Type == NotificationType.ReportResolved && n.ReportId == reportId);
        (await NotificationsScenario.List(sender)).Items.ShouldNotContain(n => n.Type == NotificationType.ContentRemoved);
    }

    // ---------- Suspended project ----------

    [Fact]
    public async Task A_suspended_project_blocks_showcase_supervisors_delete_meetings_openings_and_endorsements()
    {
        var admin = await factory.CreateAdminClientAsync();
        var owner = await factory.CreateUserAsync("Omar", "Owner");
        var member = await factory.CreateUserAsync("Mona", "Member");
        var doctor = await factory.CreateUserAsync("Dina", "Doctor");
        var reporter = await factory.CreateUserAsync();
        var skillId = await OpeningsScenario.CreateSkill(factory);
        var projectId = await Phase3Scenario.CreateProject(factory, owner, status: "Active", join: member);
        var openingId = await OpeningsScenario.CreateForProject(owner, projectId, OpeningsScenario.Body([skillId]));

        var reportId = await AdminScenario.Report(reporter, "Project", projectId, "Scam");
        await AdminScenario.ResolveOk(admin, reportId, "RemoveContent");

        await (await owner.Client.PutJsonAsync($"/api/v1/projects/{projectId}/showcase", AdminScenario.ShowcaseText))
            .ShouldFail(HttpStatusCode.Conflict, "Project.Suspended");

        await (await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/supervisors/invitations", new { email = doctor.Email }))
            .ShouldFail(HttpStatusCode.Conflict, "Project.Suspended");

        await (await owner.Client.DeleteAsync($"/api/v1/projects/{projectId}"))
            .ShouldFail(HttpStatusCode.Conflict, "Project.Suspended");

        await (await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/meetings", MeetingBody()))
            .ShouldFail(HttpStatusCode.Conflict, "Project.Suspended");

        await (await owner.Client.PutJsonAsync($"/api/v1/openings/{openingId}", OpeningsScenario.Body([skillId], title: "Edited")))
            .ShouldFail(HttpStatusCode.Conflict, "Project.Suspended");

        await (await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/endorsements",
                new { endorsedUserId = member.Id, text = EndorsementText, skillIds = Array.Empty<Guid>() }))
            .ShouldFail(HttpStatusCode.Conflict, "Project.Suspended");

        // The project is still there for its members, and works again once unsuspended
        (await owner.Client.GetAsync($"/api/v1/projects/{projectId}")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await admin.PostAsync($"/api/v1/admin/projects/{projectId}/unsuspend", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await owner.Client.PutJsonAsync($"/api/v1/projects/{projectId}/showcase", AdminScenario.ShowcaseText)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await owner.Client.PutJsonAsync($"/api/v1/openings/{openingId}", OpeningsScenario.Body([skillId], title: "Edited")))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await ActivityScenario.ScheduleMeeting(owner, projectId, "Sprint review");
        await Phase3Scenario.Endorse(owner, projectId, member, EndorsementText);
    }

    // ---------- Suspended team ----------

    [Fact]
    public async Task A_suspended_team_takes_no_new_projects_and_its_pending_invitations_cannot_be_accepted()
    {
        var admin = await factory.CreateAdminClientAsync();
        var owner = await factory.CreateUserAsync("Omar", "Owner");
        var invitee = await factory.CreateUserAsync("Ivy", "Invitee");
        var reporter = await factory.CreateUserAsync();
        var teamId = await MessagingScenario.CreateTeam(owner);
        var userProjectId = await Phase3Scenario.CreateProject(factory, owner);
        var invitationId = await NotificationsScenario.InviteToTeam(owner, teamId, invitee);
        var categoryId = await Phase3Scenario.CreateCatalogItem(factory, "categories");

        var reportId = await AdminScenario.Report(reporter, "Team", teamId, "Inappropriate");
        await AdminScenario.ResolveOk(admin, reportId, "RemoveContent");

        await (await owner.Client.PostJsonAsync("/api/v1/projects", new
            {
                name = $"Project {Guid.NewGuid():N}"[..20],
                visibility = "Public",
                type = "Personal",
                categoryId,
                technologyIds = Array.Empty<Guid>(),
                teamId
            }))
            .ShouldFail(HttpStatusCode.Conflict, "Team.Suspended");

        await (await owner.Client.PostJsonAsync($"/api/v1/projects/{userProjectId}/move-to-team", new { teamId }))
            .ShouldFail(HttpStatusCode.Conflict, "Team.Suspended");

        await (await invitee.Client.PostAsync($"/api/v1/teams/invitations/{invitationId}/accept", null))
            .ShouldFail(HttpStatusCode.Conflict, "Team.Suspended");

        // Nothing changed: the project is still the owner's and the invitee is not a member
        (await owner.Client.GetAsync($"/api/v1/projects/{userProjectId}")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await invitee.Client.GetAsync($"/api/v1/teams/{teamId}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        (await admin.PostAsync($"/api/v1/admin/teams/{teamId}/unsuspend", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await invitee.Client.PostAsync($"/api/v1/teams/invitations/{invitationId}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await owner.Client.PostJsonAsync($"/api/v1/projects/{userProjectId}/move-to-team", new { teamId })).IsSuccessStatusCode.ShouldBeTrue();
    }

    // ---------- Blocks ----------

    [Fact]
    public async Task Editing_an_accepted_endorsement_after_being_blocked_is_forbidden_and_sends_nothing()
    {
        var owner = await factory.CreateUserAsync("Omar", "Owner");
        var member = await factory.CreateUserAsync("Mona", "Member");
        var projectId = await Phase3Scenario.CreateProject(factory, owner, status: "Active", join: member);
        var endorsementId = await Phase3Scenario.Endorse(owner, projectId, member, EndorsementText);
        (await member.Client.PostAsync($"/api/v1/endorsements/{endorsementId}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var receivedBefore = await ReceivedCount(member, endorsementId);

        await BlockScenario.Block(member, owner);

        await (await owner.Client.PutJsonAsync($"/api/v1/endorsements/{endorsementId}",
                new { text = "Rewritten: built the payment flow and the whole admin panel." }))
            .ShouldFail(HttpStatusCode.Forbidden, "UserBlock.Blocked");

        (await ReceivedCount(member, endorsementId)).ShouldBe(receivedBefore);
    }

    [Fact]
    public async Task Inviting_a_blocked_or_blocking_users_email_as_supervisor_is_forbidden()
    {
        var owner = await factory.CreateUserAsync("Omar", "Owner");
        var blockedDoctor = await factory.CreateUserAsync("Badr", "Doctor");
        var blockingDoctor = await factory.CreateUserAsync("Bina", "Doctor");
        var projectId = await Phase3Scenario.CreateProject(factory, owner, status: "Active");

        await BlockScenario.Block(owner, blockedDoctor);
        await BlockScenario.Block(blockingDoctor, owner);

        await (await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/supervisors/invitations", new { email = blockedDoctor.Email }))
            .ShouldFail(HttpStatusCode.Forbidden, "UserBlock.Blocked");
        await (await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/supervisors/invitations", new { email = blockingDoctor.Email.ToUpperInvariant() }))
            .ShouldFail(HttpStatusCode.Forbidden, "UserBlock.Blocked");

        // An unblocked email still works
        await BlockScenario.Unblock(owner, blockedDoctor);
        (await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/supervisors/invitations", new { email = blockedDoctor.Email }))
            .StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    [Fact]
    public async Task A_pending_endorsement_can_still_be_declined_while_blocked()
    {
        var owner = await factory.CreateUserAsync("Omar", "Owner");
        var member = await factory.CreateUserAsync("Mona", "Member");
        var projectId = await Phase3Scenario.CreateProject(factory, owner, status: "Active", join: member);
        var endorsementId = await Phase3Scenario.Endorse(owner, projectId, member, EndorsementText);

        // Saved directly: blocking through the API deletes pending endorsements, so this is the state a failed cleanup leaves
        await InsertBlock(member.Id, owner.Id);

        await (await member.Client.PostAsync($"/api/v1/endorsements/{endorsementId}/accept", null))
            .ShouldFail(HttpStatusCode.Forbidden, "UserBlock.Blocked");
        (await member.Client.PostAsync($"/api/v1/endorsements/{endorsementId}/decline", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Unblocking_twice_in_parallel_is_fine()
    {
        var user = await factory.CreateUserAsync();
        var other = await factory.CreateUserAsync();
        await BlockScenario.Block(user, other);

        var responses = await Task.WhenAll(
            user.Client.DeleteAsync($"/api/v1/users/me/blocks/{other.Id}"),
            user.Client.DeleteAsync($"/api/v1/users/me/blocks/{other.Id}"));

        foreach (var response in responses)
            response.StatusCode.ShouldBe(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
        (await BlockScenario.List(user)).Items.ShouldBeEmpty();
    }

    // ---------- Helpers ----------

    private static object MeetingBody() => new
    {
        title = "Sprint review",
        startsAt = DateTimeOffset.UtcNow.AddDays(1),
        durationMinutes = 30,
        locationType = "Online",
        link = "https://meet.test/abc"
    };

    private static async Task<int> ReceivedCount(TestAccount user, Guid endorsementId) =>
        (await NotificationsScenario.List(user, "pageSize=100")).Items
            .Count(n => n.Type == NotificationType.EndorsementReceived && n.EndorsementId == endorsementId);

    private async Task<ProjectShowcase> Showcase(Guid projectId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await db.ProjectShowcases.AsNoTracking().SingleAsync(s => s.ProjectId == projectId);
    }

    private async Task InsertBlock(Guid blockerId, Guid blockedId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var block = UserBlock.Create(blockerId, blockedId, DateTime.UtcNow).Value;
        block.ClearDomainEvents();
        db.UserBlocks.Add(block);
        await db.SaveChangesAsync();
    }
}
