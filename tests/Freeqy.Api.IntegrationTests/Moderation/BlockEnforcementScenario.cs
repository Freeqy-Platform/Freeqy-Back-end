using System.Net;
using Freeqy.Api.IntegrationTests.Infrastructure;

namespace Freeqy.Api.IntegrationTests.Moderation;

/// <summary>Setup for the block enforcement tests: blocking and unblocking through the public API.</summary>
internal static class BlockEnforcementScenario
{
    public sealed record IdResponse(Guid Id);

    public static async Task Block(TestAccount blocker, TestAccount blocked)
    {
        var response = await blocker.Client.PutAsync($"/api/v1/users/me/blocks/{blocked.Id}", null);
        response.StatusCode.ShouldBe(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
    }

    public static async Task Unblock(TestAccount blocker, TestAccount blocked)
    {
        var response = await blocker.Client.DeleteAsync($"/api/v1/users/me/blocks/{blocked.Id}");
        response.StatusCode.ShouldBe(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
    }

    public static async Task ShouldFail(this HttpResponseMessage response, HttpStatusCode status, string code)
    {
        response.StatusCode.ShouldBe(status, await response.Content.ReadAsStringAsync());
        (await response.ErrorCodeAsync()).ShouldBe(code);
    }

    public static async Task SetSkills(TestAccount user, params Guid[] skillIds)
    {
        var response = await user.Client.PutJsonAsync("/api/v1/users/me/skills", new { skillIds });
        response.StatusCode.ShouldBe(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
    }
}
