using System.Net;
using Freeqy.Api.IntegrationTests.Infrastructure;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Moderation;

namespace Freeqy.Api.IntegrationTests.Moderation;

/// <summary>Blocking between users, for any test that needs it.</summary>
internal static class BlockScenario
{
    /// <summary><paramref name="blocker"/> blocks <paramref name="blocked"/> (asserts 204).</summary>
    public static async Task Block(TestAccount blocker, TestAccount blocked)
    {
        var response = await blocker.Client.PutAsync($"/api/v1/users/me/blocks/{blocked.Id}", null);
        response.StatusCode.ShouldBe(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
    }

    public static async Task Unblock(TestAccount blocker, TestAccount blocked) =>
        (await blocker.Client.DeleteAsync($"/api/v1/users/me/blocks/{blocked.Id}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);

    public static async Task<PagedResponse<BlockedUserResponse>> List(TestAccount user, string query = "") =>
        await (await user.Client.GetAsync($"/api/v1/users/me/blocks?{query}")).ReadAsync<PagedResponse<BlockedUserResponse>>();
}
