using System.Net;
using Freeqy.Api.IntegrationTests.Infrastructure;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Teams;
using Freeqy.Domain.Teams;

namespace Freeqy.Api.IntegrationTests.Teams;

[Collection(ApiCollection.Name)]
public sealed class TeamsEndpointsTests(FreeqyApiFactory factory)
{
    private sealed record IdResponse(Guid Id);

    private static string Unique(string prefix) => $"{prefix} {Guid.NewGuid().ToString("N")[..8]}";

    private static async Task<Guid> CreateTeam(TestAccount owner, string? name = null, string visibility = "Public") =>
        (await (await owner.Client.PostJsonAsync("/api/v1/teams", new { name = name ?? Unique("Team"), description = "We build things", visibility }))
            .ReadAsync<IdResponse>()).Id;

    private static async Task Join(TestAccount owner, Guid teamId, TestAccount user, string role = "Member")
    {
        var invitationId = (await (await owner.Client.PostJsonAsync($"/api/v1/teams/{teamId}/invitations", new { userId = user.Id, role }))
            .ReadAsync<IdResponse>()).Id;
        (await user.Client.PostAsync($"/api/v1/teams/invitations/{invitationId}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Invite_accept_and_see_the_member_list()
    {
        var owner = await factory.CreateUserAsync();
        var mona = await factory.CreateUserAsync("Mona", "Ali");
        var teamId = await CreateTeam(owner);

        var invite = await owner.Client.PostJsonAsync($"/api/v1/teams/{teamId}/invitations", new { userId = mona.Id });
        invite.StatusCode.ShouldBe(HttpStatusCode.Created);

        var pending = await (await owner.Client.GetAsync($"/api/v1/teams/{teamId}/invitations")).ReadAsync<List<TeamInvitationResponse>>();
        pending.ShouldHaveSingleItem().InviteeUserName.ShouldBe(mona.UserName);

        var mine = await (await mona.Client.GetAsync("/api/v1/teams/invitations/mine")).ReadAsync<List<TeamInvitationResponse>>();
        var invitation = mine.ShouldHaveSingleItem();
        invitation.TeamId.ShouldBe(teamId);
        invitation.Role.ShouldBe(TeamRole.Member);

        (await mona.Client.PostAsync($"/api/v1/teams/invitations/{invitation.Id}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await mona.Client.PostAsync($"/api/v1/teams/invitations/{invitation.Id}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var team = await (await mona.Client.GetAsync($"/api/v1/teams/{teamId}")).ReadAsync<TeamDetailsResponse>();
        team.MyRole.ShouldBe(TeamRole.Member);
        team.Members.Select(m => (m.UserName, m.Role)).ShouldBe([(owner.UserName, TeamRole.Owner), (mona.UserName, TeamRole.Member)]);

        var myTeams = await (await mona.Client.GetAsync("/api/v1/teams?mine=true")).ReadAsync<PagedResponse<TeamSummaryResponse>>();
        myTeams.Items.ShouldHaveSingleItem().MemberCount.ShouldBe(2);
    }

    [Fact]
    public async Task Team_endpoints_require_sign_in()
    {
        var anonymous = factory.CreateClient();

        (await anonymous.PostJsonAsync("/api/v1/teams", new { name = "x", visibility = "Public" })).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync("/api/v1/teams/invitations/mine")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Members_cannot_manage_the_team()
    {
        var owner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var outsider = await factory.CreateUserAsync();
        var teamId = await CreateTeam(owner);
        await Join(owner, teamId, member);

        var update = new { name = Unique("Hijacked"), visibility = "Public" };
        (await member.Client.PutJsonAsync($"/api/v1/teams/{teamId}", update)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await member.Client.PostJsonAsync($"/api/v1/teams/{teamId}/invitations", new { userId = outsider.Id })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await member.Client.DeleteAsync($"/api/v1/teams/{teamId}/members/{owner.Id}")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await member.Client.DeleteAsync($"/api/v1/teams/{teamId}")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await outsider.Client.GetAsync($"/api/v1/teams/{teamId}/invitations")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Private_teams_look_missing_to_outsiders()
    {
        var owner = await factory.CreateUserAsync();
        var outsider = await factory.CreateUserAsync();
        var name = Unique("Hidden");
        var teamId = await CreateTeam(owner, name, visibility: "Private");

        (await factory.CreateClient().GetAsync($"/api/v1/teams/{teamId}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await outsider.Client.GetAsync($"/api/v1/teams/{teamId}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await outsider.Client.PutJsonAsync($"/api/v1/teams/{teamId}", new { name = "x", visibility = "Public" }))
            .StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var search = await (await outsider.Client.GetAsync($"/api/v1/teams?search={Uri.EscapeDataString(name)}"))
            .ReadAsync<PagedResponse<TeamSummaryResponse>>();
        search.Items.ShouldBeEmpty();

        (await owner.Client.GetAsync($"/api/v1/teams/{teamId}")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Unknown_team_and_invitation_are_not_found()
    {
        var user = await factory.CreateUserAsync();

        (await user.Client.GetAsync($"/api/v1/teams/{Guid.NewGuid()}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await user.Client.PostAsync($"/api/v1/teams/invitations/{Guid.NewGuid()}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Someone_else_cannot_accept_my_invitation()
    {
        var owner = await factory.CreateUserAsync();
        var invitee = await factory.CreateUserAsync();
        var thief = await factory.CreateUserAsync();
        var teamId = await CreateTeam(owner);

        var invitationId = (await (await owner.Client.PostJsonAsync($"/api/v1/teams/{teamId}/invitations", new { userId = invitee.Id }))
            .ReadAsync<IdResponse>()).Id;

        (await thief.Client.PostAsync($"/api/v1/teams/invitations/{invitationId}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Team_names_are_unique()
    {
        var owner = await factory.CreateUserAsync();
        var other = await factory.CreateUserAsync();
        var name = Unique("Taken");
        await CreateTeam(owner, name);

        var duplicate = await other.Client.PostJsonAsync("/api/v1/teams", new { name = name.ToUpperInvariant(), visibility = "Public" });
        duplicate.StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Ownership_transfer_lets_the_old_owner_leave()
    {
        var owner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var teamId = await CreateTeam(owner);
        await Join(owner, teamId, member);

        (await owner.Client.PostAsync($"/api/v1/teams/{teamId}/leave", null)).StatusCode.ShouldBe(HttpStatusCode.Conflict);

        (await owner.Client.PostJsonAsync($"/api/v1/teams/{teamId}/transfer-ownership", new { newOwnerId = member.Id }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await owner.Client.PostAsync($"/api/v1/teams/{teamId}/leave", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var team = await (await member.Client.GetAsync($"/api/v1/teams/{teamId}")).ReadAsync<TeamDetailsResponse>();
        team.Members.ShouldHaveSingleItem().Role.ShouldBe(TeamRole.Owner);
    }

    [Fact]
    public async Task Owned_team_limit_is_enforced_and_deleting_frees_a_slot()
    {
        var owner = await factory.CreateUserAsync();
        var teams = new List<Guid>();
        for (var i = 0; i < Team.MaxOwnedTeamsPerUser; i++)
            teams.Add(await CreateTeam(owner));

        var tooMany = await owner.Client.PostJsonAsync("/api/v1/teams", new { name = Unique("One more"), visibility = "Public" });
        tooMany.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await tooMany.ErrorCodeAsync()).ShouldBe("Team.TooManyOwnedTeams");

        (await owner.Client.DeleteAsync($"/api/v1/teams/{teams[0]}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await owner.Client.GetAsync($"/api/v1/teams/{teams[0]}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        (await owner.Client.PostJsonAsync("/api/v1/teams", new { name = Unique("Again"), visibility = "Public" }))
            .StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    [Fact]
    public async Task Declined_and_cancelled_invitations_cannot_be_accepted()
    {
        var owner = await factory.CreateUserAsync();
        var invitee = await factory.CreateUserAsync();
        var teamId = await CreateTeam(owner);

        var first = (await (await owner.Client.PostJsonAsync($"/api/v1/teams/{teamId}/invitations", new { userId = invitee.Id }))
            .ReadAsync<IdResponse>()).Id;
        (await invitee.Client.PostAsync($"/api/v1/teams/invitations/{first}/decline", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await invitee.Client.PostAsync($"/api/v1/teams/invitations/{first}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var second = (await (await owner.Client.PostJsonAsync($"/api/v1/teams/{teamId}/invitations", new { userId = invitee.Id }))
            .ReadAsync<IdResponse>()).Id;
        (await owner.Client.DeleteAsync($"/api/v1/teams/{teamId}/invitations/{second}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await invitee.Client.PostAsync($"/api/v1/teams/invitations/{second}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }
}
