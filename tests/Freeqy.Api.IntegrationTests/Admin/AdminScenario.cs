using System.Net;
using Freeqy.Api.IntegrationTests.Endorsements;
using Freeqy.Api.IntegrationTests.Infrastructure;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Admin;

namespace Freeqy.Api.IntegrationTests.Admin;

/// <summary>Shared setup for the admin tests: reports through the public API and the admin actions on them.</summary>
internal static class AdminScenario
{
    private sealed record IdResponse(Guid Id);

    public static readonly object ShowcaseText = new { summary = "A study planner for university students", body = "Plans your week." };

    /// <summary>Reports a target through <c>POST /api/v1/reports</c> (for a showcase, the project id).</summary>
    public static async Task<Guid> Report(TestAccount reporter, string targetType, Guid targetId, string reason = "Spam", string? details = null)
    {
        var response = await reporter.Client.PostJsonAsync("/api/v1/reports", new { targetType, targetId, reason, details });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.ReadAsync<IdResponse>()).Id;
    }

    public static async Task<HttpResponseMessage> Resolve(HttpClient admin, Guid reportId, string action, string? note = null) =>
        await admin.PostJsonAsync($"/api/v1/admin/reports/{reportId}/resolve", new { action, note });

    public static async Task ResolveOk(HttpClient admin, Guid reportId, string action, string? note = null)
    {
        var response = await Resolve(admin, reportId, action, note);
        response.StatusCode.ShouldBe(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
    }

    public static async Task<HttpResponseMessage> Dismiss(HttpClient admin, Guid reportId, string? note = null) =>
        await admin.PostJsonAsync($"/api/v1/admin/reports/{reportId}/dismiss", new { note });

    public static async Task<AdminReportDetailsResponse> Details(HttpClient admin, Guid reportId) =>
        await (await admin.GetAsync($"/api/v1/admin/reports/{reportId}")).ReadAsync<AdminReportDetailsResponse>();

    public static async Task<PagedResponse<AdminReportGroupResponse>> Queue(HttpClient admin, string query = "") =>
        await (await admin.GetAsync($"/api/v1/admin/reports?pageSize=100&{query}")).ReadAsync<PagedResponse<AdminReportGroupResponse>>();

    public static async Task<AdminStatsResponse> Stats(HttpClient admin) =>
        await (await admin.GetAsync("/api/v1/admin/stats")).ReadAsync<AdminStatsResponse>();

    public static async Task<PagedResponse<AdminUserResponse>> Users(HttpClient admin, string query) =>
        await (await admin.GetAsync($"/api/v1/admin/users?{query}")).ReadAsync<PagedResponse<AdminUserResponse>>();

    public static async Task<AdminUserDetailsResponse> User(HttpClient admin, Guid userId) =>
        await (await admin.GetAsync($"/api/v1/admin/users/{userId}")).ReadAsync<AdminUserDetailsResponse>();

    /// <summary>A Completed public project with a published, live showcase.</summary>
    public static async Task<Guid> LiveShowcase(FreeqyApiFactory factory, TestAccount owner)
    {
        var projectId = await Phase3Scenario.CreateProject(factory, owner, status: "Active");
        (await owner.Client.PutJsonAsync($"/api/v1/projects/{projectId}/showcase", ShowcaseText)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await owner.Client.PostAsync($"/api/v1/projects/{projectId}/showcase/publish", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await Phase3Scenario.SetStatus(owner, projectId, "Completed");
        (await factory.CreateClient().GetAsync($"/api/v1/projects/{projectId}/showcase")).StatusCode.ShouldBe(HttpStatusCode.OK);
        return projectId;
    }
}
