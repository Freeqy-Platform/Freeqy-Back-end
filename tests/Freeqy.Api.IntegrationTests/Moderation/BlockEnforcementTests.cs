using System.Net;
using Freeqy.Api.IntegrationTests.Endorsements;
using Freeqy.Api.IntegrationTests.Infrastructure;
using Freeqy.Api.IntegrationTests.Messaging;
using Freeqy.Api.IntegrationTests.Openings;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Discovery;
using Freeqy.Application.Features.Messaging;
using Freeqy.Application.Features.Portfolios;
using Freeqy.Application.Features.Users;
using static Freeqy.Api.IntegrationTests.Moderation.BlockEnforcementScenario;

namespace Freeqy.Api.IntegrationTests.Moderation;

/// <summary>A block between two users is mutual in effect: whoever blocked whom, neither can reach the other.</summary>
[Collection(ApiCollection.Name)]
public sealed class BlockEnforcementTests(FreeqyApiFactory factory)
{
    private const string Text = "Built the whole payment flow and kept the team on track.";

    // ---------- Messaging ----------

    [Fact]
    public async Task Starting_a_DM_with_a_blocked_user_is_404_both_ways()
    {
        var alice = await factory.CreateUserAsync("Alice", "Blocker");
        var bob = await factory.CreateUserAsync("Bob", "Blocked");
        await Block(alice, bob);

        await (await bob.Client.PostJsonAsync("/api/v1/conversations/direct", new { userId = alice.Id }))
            .ShouldFail(HttpStatusCode.NotFound, "Conversation.UserNotFound");
        await (await alice.Client.PostJsonAsync("/api/v1/conversations/direct", new { userId = bob.Id }))
            .ShouldFail(HttpStatusCode.NotFound, "Conversation.UserNotFound");

        await Unblock(alice, bob);
        (await bob.Client.PostJsonAsync("/api/v1/conversations/direct", new { userId = alice.Id })).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task An_existing_DM_becomes_read_only_while_blocked_and_unblocking_restores_it()
    {
        var alice = await factory.CreateUserAsync("Alice", "Blocker");
        var bob = await factory.CreateUserAsync("Bob", "Blocked");
        var dm = await MessagingScenario.StartDm(alice, bob);
        var bobsMessage = await MessagingScenario.Post(bob, dm, "hello");

        await Block(alice, bob);

        await (await bob.Client.PostJsonAsync($"/api/v1/conversations/{dm}/messages", new { content = "still there?" }))
            .ShouldFail(HttpStatusCode.Forbidden, "Conversation.ReadOnly");
        await (await alice.Client.PostJsonAsync($"/api/v1/conversations/{dm}/messages", new { content = "bye" }))
            .ShouldFail(HttpStatusCode.Forbidden, "Conversation.ReadOnly");
        await (await bob.Client.PutJsonAsync($"/api/v1/conversations/{dm}/messages/{bobsMessage.Id}", new { content = "edited" }))
            .ShouldFail(HttpStatusCode.Forbidden, "Conversation.ReadOnly");

        // History stays readable and the DM shows as read-only
        (await MessagingScenario.Messages(bob, dm)).Items.ShouldHaveSingleItem().Id.ShouldBe(bobsMessage.Id);
        (await MessagingScenario.Conversations(bob, "type=Direct")).Items.Single(c => c.Id == dm).CanWrite.ShouldBeFalse();
        (await (await alice.Client.GetAsync($"/api/v1/conversations/{dm}")).ReadAsync<ConversationDetailsResponse>()).CanWrite.ShouldBeFalse();

        await Unblock(alice, bob);

        await MessagingScenario.Post(bob, dm, "back again");
        (await MessagingScenario.Conversations(bob, "type=Direct")).Items.Single(c => c.Id == dm).CanWrite.ShouldBeTrue();
    }

    [Fact]
    public async Task A_shared_project_chat_still_works_for_both_blocked_users()
    {
        var alice = await factory.CreateUserAsync("Alice", "Owner");
        var bob = await factory.CreateUserAsync("Bob", "Member");
        var projectId = await Phase3Scenario.CreateProject(factory, alice, join: bob);
        await Block(alice, bob);

        var general = (await MessagingScenario.Channels(alice, projectId)).Single(c => c.IsGeneral).Id;
        await MessagingScenario.Post(alice, general, "standup at 10");
        await MessagingScenario.Post(bob, general, "ok");
    }

    // ---------- Invitations ----------

    [Fact]
    public async Task Inviting_a_blocked_user_to_a_project_or_team_is_403_both_ways()
    {
        var alice = await factory.CreateUserAsync("Alice", "Owner");
        var bob = await factory.CreateUserAsync("Bob", "Owner");
        var third = await factory.CreateUserAsync("Third", "User");
        var aliceProject = await Phase3Scenario.CreateProject(factory, alice);
        var bobProject = await Phase3Scenario.CreateProject(factory, bob);
        var aliceTeam = await MessagingScenario.CreateTeam(alice);
        var bobTeam = await MessagingScenario.CreateTeam(bob);
        await Block(alice, bob);

        await (await alice.Client.PostJsonAsync($"/api/v1/projects/{aliceProject}/invitations", new { userId = bob.Id }))
            .ShouldFail(HttpStatusCode.Forbidden, "UserBlock.Blocked");
        await (await bob.Client.PostJsonAsync($"/api/v1/projects/{bobProject}/invitations", new { userId = alice.Id }))
            .ShouldFail(HttpStatusCode.Forbidden, "UserBlock.Blocked");
        await (await alice.Client.PostJsonAsync($"/api/v1/teams/{aliceTeam}/invitations", new { userId = bob.Id }))
            .ShouldFail(HttpStatusCode.Forbidden, "UserBlock.Blocked");
        await (await bob.Client.PostJsonAsync($"/api/v1/teams/{bobTeam}/invitations", new { userId = alice.Id }))
            .ShouldFail(HttpStatusCode.Forbidden, "UserBlock.Blocked");

        // Other people are unaffected
        (await alice.Client.PostJsonAsync($"/api/v1/projects/{aliceProject}/invitations", new { userId = third.Id }))
            .StatusCode.ShouldBe(HttpStatusCode.Created);
        (await bob.Client.PostJsonAsync($"/api/v1/teams/{bobTeam}/invitations", new { userId = third.Id }))
            .StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    [Fact]
    public async Task Inviting_into_a_private_project_of_someone_else_stays_404_even_when_blocked()
    {
        var alice = await factory.CreateUserAsync("Alice", "Owner");
        var bob = await factory.CreateUserAsync("Bob", "Outsider");
        var privateProject = await Phase3Scenario.CreateProject(factory, alice, visibility: "Private");
        await Block(alice, bob);

        (await bob.Client.PostJsonAsync($"/api/v1/projects/{privateProject}/invitations", new { userId = alice.Id }))
            .StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    // ---------- Endorsements ----------

    [Fact]
    public async Task Endorsing_a_blocked_user_is_403_and_an_accepted_endorsement_is_hidden_while_blocked()
    {
        var alice = await factory.CreateUserAsync("Alice", "Owner");
        var bob = await factory.CreateUserAsync("Bob", "Member");
        var carol = await factory.CreateUserAsync("Carol", "Member");
        var projectId = await Phase3Scenario.CreateProject(factory, alice, status: "Active", join: bob);
        await MessagingScenario.JoinProject(alice, projectId, carol);

        // Accepted before the block
        var endorsementId = await Phase3Scenario.Endorse(alice, projectId, bob, Text);
        (await bob.Client.PostAsync($"/api/v1/endorsements/{endorsementId}/accept", null))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await Portfolio(bob)).Endorsements.ShouldHaveSingleItem().Id.ShouldBe(endorsementId);
        (await Profile(bob)).EndorsementCount.ShouldBe(1);

        await Block(bob, alice);

        await (await alice.Client.PostJsonAsync($"/api/v1/projects/{projectId}/endorsements", new { endorsedUserId = bob.Id, text = Text }))
            .ShouldFail(HttpStatusCode.Forbidden, "UserBlock.Blocked");
        // Someone else still can
        await Phase3Scenario.Endorse(alice, projectId, carol, Text);

        (await Portfolio(bob)).Endorsements.ShouldBeEmpty();
        (await Profile(bob)).EndorsementCount.ShouldBe(0);

        await Unblock(bob, alice);

        (await Portfolio(bob)).Endorsements.ShouldHaveSingleItem().Id.ShouldBe(endorsementId);
        (await Profile(bob)).EndorsementCount.ShouldBe(1);
    }

    [Fact]
    public async Task Endorsing_in_a_private_project_the_caller_cant_see_stays_404_when_blocked()
    {
        var alice = await factory.CreateUserAsync("Alice", "Owner");
        var bob = await factory.CreateUserAsync("Bob", "Outsider");
        var privateProject = await Phase3Scenario.CreateProject(factory, alice, visibility: "Private", status: "Active");
        await Block(alice, bob);

        (await bob.Client.PostJsonAsync($"/api/v1/projects/{privateProject}/endorsements", new { endorsedUserId = alice.Id, text = Text }))
            .StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    // ---------- Openings ----------

    [Fact]
    public async Task Applying_to_an_opening_managed_by_a_blocked_user_is_403_both_ways()
    {
        var owner = await factory.CreateUserAsync("Olga", "Owner");
        var lead = await factory.CreateUserAsync("Lena", "Lead");
        var applicant = await factory.CreateUserAsync("Adam", "Applicant");
        var other = await factory.CreateUserAsync("Otto", "Applicant");
        var skill = await OpeningsScenario.CreateSkill(factory);
        var projectId = await Phase3Scenario.CreateProject(factory, owner);
        await MessagingScenario.JoinProject(owner, projectId, lead, "Lead");
        var opening = await OpeningsScenario.CreateForProject(owner, projectId, OpeningsScenario.Body([skill]));

        // Blocked with a Lead (not the owner) is enough
        await Block(lead, applicant);
        await (await applicant.Client.PostJsonAsync($"/api/v1/openings/{opening}/requests", new { message = "hi" }))
            .ShouldFail(HttpStatusCode.Forbidden, "UserBlock.Blocked");

        // The applicant blocking a manager also counts
        await Block(other, owner);
        await (await other.Client.PostJsonAsync($"/api/v1/openings/{opening}/requests", new { message = "hi" }))
            .ShouldFail(HttpStatusCode.Forbidden, "UserBlock.Blocked");

        await Unblock(lead, applicant);
        await OpeningsScenario.Apply(applicant, opening);
    }

    [Fact]
    public async Task Applying_to_a_team_opening_whose_owner_is_blocked_is_403_and_accepting_a_blocked_applicant_is_403()
    {
        var owner = await factory.CreateUserAsync("Tara", "Owner");
        var applicant = await factory.CreateUserAsync("Adam", "Applicant");
        var skill = await OpeningsScenario.CreateSkill(factory);
        var teamId = await MessagingScenario.CreateTeam(owner);
        var opening = await OpeningsScenario.CreateForTeam(owner, teamId, OpeningsScenario.Body([skill]));

        await Block(owner, applicant);
        await (await applicant.Client.PostJsonAsync($"/api/v1/openings/{opening}/requests", new { message = "hi" }))
            .ShouldFail(HttpStatusCode.Forbidden, "UserBlock.Blocked");
        await Unblock(owner, applicant);

        // A request made before a block: the block's cleanup may withdraw it, otherwise accepting it is refused
        var requestId = await OpeningsScenario.Apply(applicant, opening);
        await Block(applicant, owner);
        var accept = await owner.Client.PostAsync($"/api/v1/openings/requests/{requestId}/accept", null);
        accept.IsSuccessStatusCode.ShouldBeFalse();
    }

    // ---------- Users and portfolio ----------

    [Fact]
    public async Task User_search_leaves_out_blocked_users_both_ways()
    {
        var token = $"Blk{Guid.NewGuid().ToString("N")[..8]}";
        var alice = await factory.CreateUserAsync(token, "Alice");
        var bob = await factory.CreateUserAsync(token, "Bob");
        var carol = await factory.CreateUserAsync(token, "Carol");
        await Block(alice, bob);

        // The search doesn't leave out the caller themselves
        (await Search(alice, token)).ShouldBe([alice.Id, carol.Id], ignoreOrder: true);
        (await Search(bob, token)).ShouldBe([bob.Id, carol.Id], ignoreOrder: true);
        (await Search(carol, token)).ShouldBe([alice.Id, bob.Id, carol.Id], ignoreOrder: true);
    }

    [Fact]
    public async Task Public_profile_and_portfolio_are_404_for_the_blocked_pair_only()
    {
        var alice = await factory.CreateUserAsync("Alice", "Blocker");
        var bob = await factory.CreateUserAsync("Bob", "Blocked");
        var carol = await factory.CreateUserAsync("Carol", "Third");
        await Block(alice, bob);

        foreach (var (viewer, target) in new[] { (alice, bob), (bob, alice) })
        {
            await (await viewer.Client.GetAsync($"/api/v1/users/{target.Id}")).ShouldFail(HttpStatusCode.NotFound, "User.NotFound");
            await (await viewer.Client.GetAsync($"/api/v1/users/by-username/{target.UserName}")).ShouldFail(HttpStatusCode.NotFound, "User.NotFound");
            await (await viewer.Client.GetAsync($"/api/v1/portfolio/{target.UserName}")).ShouldFail(HttpStatusCode.NotFound, "Portfolio.NotFound");
        }

        var anonymous = factory.CreateClient();
        foreach (var client in new[] { anonymous, carol.Client })
        {
            (await client.GetAsync($"/api/v1/users/{bob.Id}")).StatusCode.ShouldBe(HttpStatusCode.OK);
            (await client.GetAsync($"/api/v1/users/by-username/{alice.UserName}")).StatusCode.ShouldBe(HttpStatusCode.OK);
            (await client.GetAsync($"/api/v1/portfolio/{bob.UserName}")).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        // Their own views are unaffected
        (await alice.Client.GetAsync($"/api/v1/portfolio/{alice.UserName}")).StatusCode.ShouldBe(HttpStatusCode.OK);

        await Unblock(alice, bob);
        (await bob.Client.GetAsync($"/api/v1/users/{alice.Id}")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await alice.Client.GetAsync($"/api/v1/portfolio/{bob.UserName}")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Suggested_members_leave_out_users_blocked_with_the_caller()
    {
        var owner = await factory.CreateUserAsync("Mgr", "Owner");
        var skill = await OpeningsScenario.CreateSkill(factory);
        var projectId = await Phase3Scenario.CreateProject(factory, owner);
        var opening = await OpeningsScenario.CreateForProject(owner, projectId, OpeningsScenario.Body([skill]));

        var blockedByOwner = await factory.CreateUserAsync("Blocked", "ByOwner");
        var blockedOwner = await factory.CreateUserAsync("Blocked", "TheOwner");
        var fine = await factory.CreateUserAsync("Fine", "Candidate");
        foreach (var user in new[] { blockedByOwner, blockedOwner, fine })
            await SetSkills(user, skill);

        await Block(owner, blockedByOwner);
        await Block(blockedOwner, owner);

        var suggested = await (await owner.Client.GetAsync($"/api/v1/openings/{opening}/suggested-members?pageSize=100"))
            .ReadAsync<PagedResponse<SuggestedMemberResponse>>();
        suggested.Items.Select(x => x.UserId).ShouldBe([fine.Id]);
    }

    // ---------- 401 ----------

    [Fact]
    public async Task Blocking_needs_a_signed_in_user()
    {
        var bob = await factory.CreateUserAsync("Bob", "Target");
        (await factory.CreateClient().PutAsync($"/api/v1/users/me/blocks/{bob.Id}", null)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    private async Task<PortfolioResponse> Portfolio(TestAccount user) =>
        await (await factory.CreateClient().GetAsync($"/api/v1/portfolio/{user.UserName}")).ReadAsync<PortfolioResponse>();

    private async Task<PublicProfileResponse> Profile(TestAccount user) =>
        await (await factory.CreateClient().GetAsync($"/api/v1/users/by-username/{user.UserName}")).ReadAsync<PublicProfileResponse>();

    private static async Task<List<Guid>> Search(TestAccount caller, string term) =>
        (await (await caller.Client.GetAsync($"/api/v1/users?search={term}&pageSize=100")).ReadAsync<PagedResponse<UserSummaryResponse>>())
        .Items.Select(u => u.Id).ToList();
}
