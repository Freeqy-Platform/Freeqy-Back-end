using System.Net;
using Freeqy.Api.IntegrationTests.Infrastructure;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Messaging;
using Freeqy.Domain.Messaging;

namespace Freeqy.Api.IntegrationTests.Messaging;

[Collection(ApiCollection.Name)]
public sealed class MessagingEndpointsTests(FreeqyApiFactory factory)
{
    private readonly MessagingScenario _s = new(factory);

    [Fact]
    public async Task Dm_send_read_edit_and_delete()
    {
        var ali = await factory.CreateUserAsync("Ali", "Hassan");
        var mona = await factory.CreateUserAsync("Mona", "Adel");

        var id = await MessagingScenario.StartDm(ali, mona);
        (await MessagingScenario.StartDm(mona, ali)).ShouldBe(id);

        var sent = await (await ali.Client.PostJsonAsync($"/api/v1/conversations/{id}/messages", new { content = "  Hi Mona  " }))
            .ReadAsync<MessageResponse>();
        sent.Content.ShouldBe("Hi Mona");

        var inbox = await MessagingScenario.Conversations(mona);
        var summary = inbox.Items.ShouldHaveSingleItem();
        summary.Type.ShouldBe(ConversationType.Direct);
        summary.Title.ShouldBe("Ali Hassan");
        summary.OtherUser!.UserId.ShouldBe(ali.Id);
        summary.UnreadCount.ShouldBe(1);
        summary.LastMessage!.Content.ShouldBe("Hi Mona");
        summary.CanWrite.ShouldBeTrue();

        (await mona.Client.PostAsync($"/api/v1/conversations/{id}/read", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await MessagingScenario.Conversations(mona)).Items.Single().UnreadCount.ShouldBe(0);

        var details = await (await ali.Client.GetAsync($"/api/v1/conversations/{id}")).ReadAsync<ConversationDetailsResponse>();
        details.Participants.Single(p => p.UserId == mona.Id).LastReadAt.ShouldBeGreaterThanOrEqualTo(sent.SentAt);

        var edited = await (await ali.Client.PutJsonAsync($"/api/v1/conversations/{id}/messages/{sent.Id}", new { content = "Hi Mona!" }))
            .ReadAsync<MessageResponse>();
        edited.EditedAt.ShouldNotBeNull();

        (await ali.Client.DeleteAsync($"/api/v1/conversations/{id}/messages/{sent.Id}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var page = await MessagingScenario.Messages(mona, id);
        var deleted = page.Items.ShouldHaveSingleItem();
        deleted.IsDeleted.ShouldBeTrue();
        deleted.Content.ShouldBeNull();
        page.NextBefore.ShouldBeNull();
    }

    [Fact]
    public async Task Messages_page_backwards()
    {
        var ali = await factory.CreateUserAsync();
        var mona = await factory.CreateUserAsync();
        var id = await MessagingScenario.StartDm(ali, mona);
        for (var i = 1; i <= 5; i++)
            await MessagingScenario.Post(ali, id, $"m{i}");

        var newest = await MessagingScenario.Messages(mona, id, "limit=2");
        newest.Items.Select(m => m.Content).ShouldBe(["m4", "m5"]);

        var older = await MessagingScenario.Messages(mona, id, $"limit=2&before={Uri.EscapeDataString(newest.NextBefore!.Value.ToString("O"))}");
        older.Items.Select(m => m.Content).ShouldBe(["m2", "m3"]);
    }

    [Fact]
    public async Task Messaging_requires_sign_in()
    {
        var anonymous = factory.CreateClient();
        var id = Guid.NewGuid();

        (await anonymous.GetAsync("/api/v1/conversations")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.PostJsonAsync("/api/v1/conversations/direct", new { userId = id })).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync($"/api/v1/conversations/{id}/messages")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.PostJsonAsync($"/api/v1/conversations/{id}/messages", new { content = "x" })).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync($"/api/v1/teams/{id}/conversation")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync($"/api/v1/projects/{id}/channels")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Outsiders_get_not_found()
    {
        var ali = await factory.CreateUserAsync();
        var mona = await factory.CreateUserAsync();
        var outsider = await factory.CreateUserAsync();
        var id = await MessagingScenario.StartDm(ali, mona);
        var message = await MessagingScenario.Post(ali, id, "private");

        (await outsider.Client.GetAsync($"/api/v1/conversations/{id}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await outsider.Client.GetAsync($"/api/v1/conversations/{id}/messages")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await outsider.Client.PostJsonAsync($"/api/v1/conversations/{id}/messages", new { content = "hi" })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await outsider.Client.DeleteAsync($"/api/v1/conversations/{id}/messages/{message.Id}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await outsider.Client.GetAsync($"/api/v1/conversations/{Guid.NewGuid()}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var unknownUser = await outsider.Client.PostJsonAsync("/api/v1/conversations/direct", new { userId = Guid.NewGuid() });
        unknownUser.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await unknownUser.ErrorCodeAsync()).ShouldBe("Conversation.UserNotFound");

        (await outsider.Client.PostJsonAsync("/api/v1/conversations/direct", new { userId = outsider.Id }))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var privateProject = await _s.CreateProject(ali, visibility: "Private");
        (await outsider.Client.GetAsync($"/api/v1/projects/{privateProject}/channels")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Others_cannot_change_your_messages_or_manage_channels()
    {
        var ali = await factory.CreateUserAsync();
        var mona = await factory.CreateUserAsync();
        var outsider = await factory.CreateUserAsync();
        var id = await MessagingScenario.StartDm(ali, mona);
        var message = await MessagingScenario.Post(ali, id, "mine");

        var edit = await mona.Client.PutJsonAsync($"/api/v1/conversations/{id}/messages/{message.Id}", new { content = "yours" });
        edit.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await edit.ErrorCodeAsync()).ShouldBe("Message.NotYourMessage");
        (await mona.Client.DeleteAsync($"/api/v1/conversations/{id}/messages/{message.Id}")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        var projectId = await _s.CreateProject(ali);
        await MessagingScenario.JoinProject(ali, projectId, mona);

        (await mona.Client.PostJsonAsync($"/api/v1/projects/{projectId}/channels", new { name = "random" }))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await outsider.Client.GetAsync($"/api/v1/projects/{projectId}/channels")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Team_conversation_follows_membership()
    {
        var owner = await factory.CreateUserAsync();
        var mona = await factory.CreateUserAsync();
        var teamId = await MessagingScenario.CreateTeam(owner);

        // Created by the TeamCreated event; the list endpoint doesn't repair anything
        var teamConversation = (await MessagingScenario.Conversations(owner, "type=Team")).Items.ShouldHaveSingleItem();
        teamConversation.TeamId.ShouldBe(teamId);

        await MessagingScenario.JoinTeam(owner, teamId, mona, "Member");
        (await MessagingScenario.Conversations(mona, "type=Team")).Items.ShouldHaveSingleItem().Id.ShouldBe(teamConversation.Id);
        await MessagingScenario.Post(owner, teamConversation.Id, "before");

        (await owner.Client.DeleteAsync($"/api/v1/teams/{teamId}/members/{mona.Id}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await MessagingScenario.Post(owner, teamConversation.Id, "after");

        var readOnly = (await MessagingScenario.Conversations(mona, "type=Team")).Items.ShouldHaveSingleItem();
        readOnly.CanWrite.ShouldBeFalse();
        readOnly.LastMessage!.Content.ShouldBe("before");
        (await MessagingScenario.Messages(mona, teamConversation.Id)).Items.Select(m => m.Content).ShouldBe(["before"]);

        var post = await mona.Client.PostJsonAsync($"/api/v1/conversations/{teamConversation.Id}/messages", new { content = "let me in" });
        post.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await post.ErrorCodeAsync()).ShouldBe("Conversation.ReadOnly");

        (await mona.Client.GetAsync($"/api/v1/teams/{teamId}/conversation")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        var details = await (await owner.Client.GetAsync($"/api/v1/teams/{teamId}/conversation")).ReadAsync<ConversationDetailsResponse>();
        details.Participants.ShouldHaveSingleItem().UserId.ShouldBe(owner.Id);

        // Coming back restores write access and the full history
        await MessagingScenario.JoinTeam(owner, teamId, mona, "Member");
        (await MessagingScenario.Messages(mona, teamConversation.Id)).Items.Select(m => m.Content).ShouldBe(["before", "after"]);
        await MessagingScenario.Post(mona, teamConversation.Id, "back");
    }

    [Fact]
    public async Task Project_conversations_include_team_admins_and_follow_members()
    {
        var owner = await factory.CreateUserAsync();
        var admin = await factory.CreateUserAsync();
        var plainTeamMember = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var other = await factory.CreateUserAsync();
        var teamId = await MessagingScenario.CreateTeam(owner);
        await MessagingScenario.JoinTeam(owner, teamId, admin, "Admin");
        await MessagingScenario.JoinTeam(owner, teamId, plainTeamMember, "Member");
        var projectId = await _s.CreateProject(owner, teamId: teamId);
        await MessagingScenario.JoinProject(owner, projectId, member);
        await MessagingScenario.JoinProject(owner, projectId, other);

        var general = (await MessagingScenario.Conversations(admin, "type=Project")).Items.ShouldHaveSingleItem();
        general.ProjectId.ShouldBe(projectId);
        (await MessagingScenario.Conversations(member, "type=Project")).Items.ShouldHaveSingleItem().Id.ShouldBe(general.Id);
        (await MessagingScenario.Conversations(plainTeamMember, "type=Project")).Items.ShouldBeEmpty();

        var design = await MessagingScenario.CreateChannel(owner, projectId, new { name = "Design", isPrivate = false });
        var secret = await MessagingScenario.CreateChannel(owner, projectId, new { name = "secret", isPrivate = true, memberIds = new[] { member.Id } });

        (await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/channels", new { name = "design" })).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/channels", new { name = "#general" })).StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var adminView = await MessagingScenario.Channels(admin, projectId);
        adminView.Select(c => (c.Name, c.IsMember)).ShouldBe([("general", true), ("Design", true), ("secret", false)]);
        (await admin.Client.GetAsync($"/api/v1/conversations/{secret}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var otherView = await MessagingScenario.Channels(other, projectId);
        otherView.Select(c => c.Name).ShouldBe(["general", "Design"]);
        (await other.Client.GetAsync($"/api/v1/conversations/{secret}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await other.Client.PostJsonAsync($"/api/v1/projects/{projectId}/channels/{secret}/members", new { userId = other.Id }))
            .StatusCode.ShouldBe(HttpStatusCode.NotFound);

        await MessagingScenario.Post(member, secret, "psst");
        (await admin.Client.PostJsonAsync($"/api/v1/projects/{projectId}/channels/{secret}/members", new { userId = admin.Id }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await MessagingScenario.Messages(admin, secret)).Items.Select(m => m.Content).ShouldBe(["psst"]);

        (await member.Client.PostAsync($"/api/v1/projects/{projectId}/leave", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var memberInbox = await MessagingScenario.Conversations(member);
        memberInbox.Items.Where(c => c.ProjectId == projectId).ShouldAllBe(c => !c.CanWrite);
        memberInbox.Items.Select(c => c.Id).ShouldContain(design);

        // A team member promoted to Admin joins the project conversations
        (await owner.Client.PutJsonAsync($"/api/v1/teams/{teamId}/members/{plainTeamMember.Id}/role", new { role = "Admin" }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await MessagingScenario.Conversations(plainTeamMember, "type=Project")).Items.ShouldHaveSingleItem().Id.ShouldBe(general.Id);
    }

    [Fact]
    public async Task Moving_a_project_to_a_team_brings_in_its_admins()
    {
        var owner = await factory.CreateUserAsync();
        var admin = await factory.CreateUserAsync();
        var teamId = await MessagingScenario.CreateTeam(owner);
        await MessagingScenario.JoinTeam(owner, teamId, admin, "Admin");
        var projectId = await _s.CreateProject(owner);
        (await MessagingScenario.Conversations(admin, "type=Project")).Items.ShouldBeEmpty();

        (await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/move-to-team", new { teamId }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await MessagingScenario.Conversations(admin, "type=Project")).Items.ShouldHaveSingleItem().ProjectId.ShouldBe(projectId);
    }

    [Fact]
    public async Task Deleting_a_project_archives_its_conversations()
    {
        var owner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        await MessagingScenario.JoinProject(owner, projectId, member);
        var channel = await MessagingScenario.CreateChannel(owner, projectId, new { name = "random" });
        await MessagingScenario.Post(member, channel, "last words");

        (await owner.Client.DeleteAsync($"/api/v1/projects/{projectId}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var archived = (await MessagingScenario.Conversations(member)).Items.Where(c => c.ProjectId == projectId).ToList();
        archived.Count.ShouldBe(2);
        archived.ShouldAllBe(c => c.IsArchived && !c.CanWrite);
        (await MessagingScenario.Messages(member, channel)).Items.ShouldHaveSingleItem().Content.ShouldBe("last words");
        (await member.Client.PostJsonAsync($"/api/v1/conversations/{channel}/messages", new { content = "hello?" }))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await member.Client.GetAsync($"/api/v1/projects/{projectId}/channels")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Archived_channels_free_their_name_and_take_no_messages()
    {
        var owner = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        var channel = await MessagingScenario.CreateChannel(owner, projectId, new { name = "standup" });

        (await owner.Client.PostAsync($"/api/v1/projects/{projectId}/channels/{channel}/archive", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await owner.Client.PostJsonAsync($"/api/v1/conversations/{channel}/messages", new { content = "x" })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        await MessagingScenario.CreateChannel(owner, projectId, new { name = "standup" });
        (await MessagingScenario.Channels(owner, projectId)).Count(c => c.Name == "standup").ShouldBe(2);
    }
}

/// <summary>Shared setup for messaging tests: teams, projects, DMs and channels through the public API.</summary>
internal sealed class MessagingScenario(FreeqyApiFactory factory)
{
    private sealed record IdResponse(Guid Id);

    private static string Unique(string prefix) => $"{prefix} {Guid.NewGuid().ToString("N")[..8]}";

    public async Task<Guid> CreateProject(TestAccount owner, string visibility = "Public", Guid? teamId = null, string type = "Personal")
    {
        var admin = await factory.CreateAdminClientAsync();
        var categoryId = (await (await admin.PostJsonAsync("/api/v1/catalog/categories", new { name = Unique("Category") })).ReadAsync<IdResponse>()).Id;
        var response = await owner.Client.PostJsonAsync("/api/v1/projects",
            new { name = Unique("Project"), visibility, categoryId, technologyIds = Array.Empty<Guid>(), teamId, type });
        return (await response.ReadAsync<IdResponse>()).Id;
    }

    public static async Task<Guid> CreateTeam(TestAccount owner) =>
        (await (await owner.Client.PostJsonAsync("/api/v1/teams", new { name = Unique("Team"), visibility = "Public" })).ReadAsync<IdResponse>()).Id;

    public static async Task JoinTeam(TestAccount owner, Guid teamId, TestAccount user, string role)
    {
        var invitationId = (await (await owner.Client.PostJsonAsync($"/api/v1/teams/{teamId}/invitations", new { userId = user.Id, role }))
            .ReadAsync<IdResponse>()).Id;
        (await user.Client.PostAsync($"/api/v1/teams/invitations/{invitationId}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    public static async Task JoinProject(TestAccount owner, Guid projectId, TestAccount user, string role = "Member")
    {
        var invitationId = (await (await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/invitations", new { userId = user.Id, role }))
            .ReadAsync<IdResponse>()).Id;
        (await user.Client.PostAsync($"/api/v1/projects/invitations/{invitationId}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    public static async Task<Guid> StartDm(TestAccount from, TestAccount to) =>
        (await (await from.Client.PostJsonAsync("/api/v1/conversations/direct", new { userId = to.Id })).ReadAsync<IdResponse>()).Id;

    public static async Task<Guid> CreateChannel(TestAccount user, Guid projectId, object body)
    {
        var response = await user.Client.PostJsonAsync($"/api/v1/projects/{projectId}/channels", body);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.ReadAsync<IdResponse>()).Id;
    }

    public static async Task<MessageResponse> Post(TestAccount user, Guid conversationId, string content)
    {
        var response = await user.Client.PostJsonAsync($"/api/v1/conversations/{conversationId}/messages", new { content });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return await response.ReadAsync<MessageResponse>();
    }

    public static async Task<PagedResponse<ConversationSummaryResponse>> Conversations(TestAccount user, string query = "") =>
        await (await user.Client.GetAsync($"/api/v1/conversations?{query}")).ReadAsync<PagedResponse<ConversationSummaryResponse>>();

    public static async Task<MessagesPageResponse> Messages(TestAccount user, Guid conversationId, string query = "") =>
        await (await user.Client.GetAsync($"/api/v1/conversations/{conversationId}/messages?{query}")).ReadAsync<MessagesPageResponse>();

    public static async Task<List<ChannelResponse>> Channels(TestAccount user, Guid projectId) =>
        await (await user.Client.GetAsync($"/api/v1/projects/{projectId}/channels")).ReadAsync<List<ChannelResponse>>();
}
