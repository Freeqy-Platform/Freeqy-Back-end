using System.Net;
using Freeqy.Api.IntegrationTests.Infrastructure;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Moderation;
using Freeqy.Domain.Moderation;
using Freeqy.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Freeqy.Api.IntegrationTests.Moderation;

/// <summary>Helpers for the user-side report tests.</summary>
internal static class ReportScenario
{
    private sealed record IdResponse(Guid Id);

    public static Task<HttpResponseMessage> Send(
        HttpClient client, string targetType, Guid targetId, string reason = "Spam", string? details = null) =>
        client.PostJsonAsync("/api/v1/reports", new { targetType, targetId, reason, details });

    /// <summary>Reports and expects 201; returns the report id.</summary>
    public static async Task<Guid> Report(TestAccount reporter, string targetType, Guid targetId, string reason = "Spam", string? details = null)
    {
        var response = await Send(reporter.Client, targetType, targetId, reason, details);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.ReadAsync<IdResponse>()).Id;
    }

    public static async Task<PagedResponse<MyReportResponse>> Mine(TestAccount user, string query = "")
    {
        var response = await user.Client.GetAsync($"/api/v1/reports/mine?{query}");
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.ReadAsync<PagedResponse<MyReportResponse>>();
    }

    /// <summary>The stored row (owner and snapshot aren't in any user-facing response).</summary>
    public static async Task<Report> Stored(FreeqyApiFactory factory, Guid reportId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await db.Reports.AsNoTracking().SingleAsync(r => r.Id == reportId);
    }
}
