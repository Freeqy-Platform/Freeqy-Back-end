using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Domain.Catalog;
using Freeqy.Domain.Common;
using Freeqy.Domain.Moderation;
using Freeqy.Domain.Openings;
using Freeqy.Domain.Projects;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Admin;

public sealed record AdminUserStats(int Total, int Confirmed, int Blocked, int NewLast7Days, int NewLast30Days);

public sealed record AdminStatusCount(ProjectStatus Status, int Count);

/// <summary>Live (not deleted) projects. <paramref name="Suspended"/> is counted inside the statuses too.</summary>
public sealed record AdminProjectStats(int Total, IReadOnlyList<AdminStatusCount> ByStatus, int Suspended);

public sealed record AdminTeamStats(int Total, int Suspended);

/// <summary>A UTC day and how many accounts were created on it.</summary>
public sealed record AdminDailyCount(DateOnly Date, int Count);

public sealed record AdminStatsResponse(
    AdminUserStats Users,
    AdminProjectStats Projects,
    AdminTeamStats Teams,
    int OpenOpenings,
    int OpenReports,
    int PendingSkills,
    IReadOnlyList<AdminDailyCount> SignUpsPerDay);

/// <summary>Admin: platform numbers for the dashboard. Sign-ups cover the last 30 UTC days, today included.</summary>
public sealed record GetAdminStatsQuery : IQuery<AdminStatsResponse>;

public sealed class GetAdminStatsQueryHandler(IApplicationDbContext db, TimeProvider timeProvider)
    : IQueryHandler<GetAdminStatsQuery, AdminStatsResponse>
{
    public const int SignUpDays = 30;

    public async ValueTask<Result<AdminStatsResponse>> Handle(GetAdminStatsQuery query, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var today = now.Date;
        var from = today.AddDays(-(SignUpDays - 1));
        var last7 = now.AddDays(-7);
        var last30 = now.AddDays(-30);

        var users = new AdminUserStats(
            await db.Users.CountAsync(cancellationToken),
            await db.Users.CountAsync(u => u.EmailConfirmed, cancellationToken),
            await db.Users.CountAsync(u => u.BlockedAt != null, cancellationToken),
            await db.Users.CountAsync(u => u.CreatedAt >= last7, cancellationToken),
            await db.Users.CountAsync(u => u.CreatedAt >= last30, cancellationToken));

        var byStatus = await db.Projects
            .GroupBy(p => p.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);
        var projects = new AdminProjectStats(
            byStatus.Sum(s => s.Count),
            Enum.GetValues<ProjectStatus>()
                .Select(s => new AdminStatusCount(s, byStatus.FirstOrDefault(x => x.Status == s)?.Count ?? 0))
                .ToList(),
            await db.Projects.CountAsync(p => p.SuspendedAt != null, cancellationToken));

        var teams = new AdminTeamStats(
            await db.Teams.CountAsync(cancellationToken),
            await db.Teams.CountAsync(t => t.SuspendedAt != null, cancellationToken));

        var openOpenings = await db.Openings.CountAsync(o => o.Status == OpeningStatus.Open, cancellationToken);
        var openReports = await db.Reports.CountAsync(
            r => r.Status == ReportStatus.Open || r.Status == ReportStatus.InReview, cancellationToken);
        var pendingSkills = await db.Skills.CountAsync(s => s.Status == SkillStatus.Pending, cancellationToken);

        var signUps = await db.Users
            .Where(u => u.CreatedAt >= from)
            .GroupBy(u => u.CreatedAt.Date)
            .Select(g => new { Day = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);
        var perDay = Enumerable.Range(0, SignUpDays)
            .Select(i => from.AddDays(i))
            .Select(day => new AdminDailyCount(DateOnly.FromDateTime(day), signUps.FirstOrDefault(s => s.Day == day)?.Count ?? 0))
            .ToList();

        return new AdminStatsResponse(users, projects, teams, openOpenings, openReports, pendingSkills, perDay);
    }
}
