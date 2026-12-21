using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Email;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Application.Abstractions.Storage;
using Freeqy.Application.Features.Files;
using Freeqy.Domain.Common;
using Freeqy.Domain.Moderation;
using Freeqy.Domain.Users;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Freeqy.Application.Features.Admin;

/// <summary>Someone on a report, as admins see them (email included).</summary>
public sealed record AdminPersonResponse(Guid Id, string UserName, string FirstName, string LastName, string Email);

/// <summary>Every matching report on one target, grouped.</summary>
public sealed record AdminReportGroupResponse(
    ReportTargetType TargetType,
    Guid TargetId,
    AdminPersonResponse? TargetOwner,
    int ReportCount,
    IReadOnlyList<ReportReason> Reasons,
    Guid LatestReportId,
    DateTime LatestReportedAt,
    DateTime FirstReportedAt,
    ReportStatus LatestStatus);

public sealed record AdminOtherReportResponse(Guid Id, Guid ReporterId, ReportReason Reason, ReportStatus Status, DateTime CreatedAt);

/// <summary>
/// The target as it is now. <paramref name="IsSuspended"/>: projects and teams; <paramref name="IsDeleted"/>: messages,
/// projects and teams; <paramref name="IsPublished"/>: showcases. Null when it doesn't apply.
/// </summary>
public sealed record AdminReportTargetState(bool Exists, bool? IsSuspended, bool? IsDeleted, bool? IsPublished);

public sealed record AdminReportDetailsResponse(
    Guid Id,
    AdminPersonResponse? Reporter,
    ReportTargetType TargetType,
    Guid TargetId,
    AdminPersonResponse? TargetOwner,
    ReportReason Reason,
    string? Details,
    string? Snapshot,
    ReportStatus Status,
    DateTime CreatedAt,
    AdminPersonResponse? Reviewer,
    DateTime? ReviewStartedAt,
    ReportAction? Action,
    string? AdminNote,
    AdminPersonResponse? ClosedBy,
    DateTime? ClosedAt,
    IReadOnlyList<AdminOtherReportResponse> OtherReports,
    AdminReportTargetState Target);

// ---------- Queue ----------

/// <summary>
/// Admin: the reports queue, grouped by target. <paramref name="Status"/> filters the reports before grouping (default:
/// open, i.e. Open and InReview). Most reported first, then the most recently reported.
/// </summary>
public sealed record ListAdminReportsQuery(
    ReportStatus? Status = null,
    ReportTargetType? TargetType = null,
    ReportReason? Reason = null,
    int Page = 1,
    int PageSize = Paging.DefaultPageSize) : IQuery<PagedResponse<AdminReportGroupResponse>>;

internal sealed class ListAdminReportsQueryValidator : AbstractValidator<ListAdminReportsQuery>
{
    public ListAdminReportsQueryValidator()
    {
        RuleFor(x => x.Status).IsInEnum();
        RuleFor(x => x.TargetType).IsInEnum();
        RuleFor(x => x.Reason).IsInEnum();
        this.ValidPaging(x => x.Page, x => x.PageSize);
    }
}

public sealed class ListAdminReportsQueryHandler(IApplicationDbContext db)
    : IQueryHandler<ListAdminReportsQuery, PagedResponse<AdminReportGroupResponse>>
{
    public async ValueTask<Result<PagedResponse<AdminReportGroupResponse>>> Handle(ListAdminReportsQuery query, CancellationToken cancellationToken)
    {
        var reports = db.Reports.AsQueryable();
        reports = query.Status is { } status
            ? reports.Where(r => r.Status == status)
            : reports.Where(r => r.Status == ReportStatus.Open || r.Status == ReportStatus.InReview);
        if (query.TargetType is { } targetType)
            reports = reports.Where(r => r.TargetType == targetType);
        if (query.Reason is { } reason)
            reports = reports.Where(r => r.Reason == reason);

        var groups = reports
            .GroupBy(r => new { r.TargetType, r.TargetId })
            .Select(g => new
            {
                g.Key.TargetType,
                g.Key.TargetId,
                Count = g.Count(),
                Latest = g.Max(r => r.CreatedAt),
                First = g.Min(r => r.CreatedAt)
            });

        var total = await groups.CountAsync(cancellationToken);
        var page = await groups
            .OrderByDescending(g => g.Count)
            .ThenByDescending(g => g.Latest)
            .ThenBy(g => g.TargetId)
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .ToListAsync(cancellationToken);

        var targetIds = page.Select(g => g.TargetId).Distinct().ToList();
        var rows = await reports
            .Where(r => targetIds.Contains(r.TargetId))
            .Select(r => new { r.Id, r.TargetType, r.TargetId, r.TargetOwnerId, r.Reason, r.Status, r.CreatedAt })
            .ToListAsync(cancellationToken);

        var ownerIds = rows.Where(r => r.TargetOwnerId != null).Select(r => r.TargetOwnerId!.Value).Distinct().ToList();
        var people = await db.AdminPeopleAsync(ownerIds, cancellationToken);

        var items = page.Select(g =>
        {
            var inGroup = rows.Where(r => r.TargetType == g.TargetType && r.TargetId == g.TargetId).ToList();
            var latest = inGroup.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).First();
            var ownerId = latest.TargetOwnerId ?? inGroup.FirstOrDefault(r => r.TargetOwnerId != null)?.TargetOwnerId;
            return new AdminReportGroupResponse(
                g.TargetType,
                g.TargetId,
                ownerId is { } o ? people.GetValueOrDefault(o) : null,
                g.Count,
                inGroup.Select(r => r.Reason).Distinct().Order().ToList(),
                latest.Id,
                g.Latest,
                g.First,
                latest.Status);
        }).ToList();

        return new PagedResponse<AdminReportGroupResponse>(items, query.Page, query.PageSize, total);
    }
}

// ---------- Details ----------

public sealed record GetAdminReportQuery(Guid ReportId) : IQuery<AdminReportDetailsResponse>;

public sealed class GetAdminReportQueryHandler(IApplicationDbContext db) : IQueryHandler<GetAdminReportQuery, AdminReportDetailsResponse>
{
    public async ValueTask<Result<AdminReportDetailsResponse>> Handle(GetAdminReportQuery query, CancellationToken cancellationToken)
    {
        var report = await db.Reports.AsNoTracking().FirstOrDefaultAsync(r => r.Id == query.ReportId, cancellationToken);
        if (report is null)
            return ReportErrors.NotFound;

        var others = await db.Reports
            .Where(r => r.TargetType == report.TargetType && r.TargetId == report.TargetId && r.Id != report.Id)
            .OrderByDescending(r => r.CreatedAt)
            .Select(r => new AdminOtherReportResponse(r.Id, r.ReporterId, r.Reason, r.Status, r.CreatedAt))
            .ToListAsync(cancellationToken);

        Guid?[] ids = [report.ReporterId, report.TargetOwnerId, report.ReviewerId, report.ClosedById];
        var people = await db.AdminPeopleAsync(ids.Where(i => i != null).Select(i => i!.Value).Distinct().ToList(), cancellationToken);
        AdminPersonResponse? Person(Guid? id) => id is { } value ? people.GetValueOrDefault(value) : null;

        var target = await TargetStateAsync(report.TargetType, report.TargetId, cancellationToken);

        return new AdminReportDetailsResponse(
            report.Id, Person(report.ReporterId), report.TargetType, report.TargetId, Person(report.TargetOwnerId), report.Reason,
            report.Details, report.Snapshot, report.Status, report.CreatedAt, Person(report.ReviewerId), report.ReviewStartedAt,
            report.Action, report.AdminNote, Person(report.ClosedById), report.ClosedAt, others, target);
    }

    private async Task<AdminReportTargetState> TargetStateAsync(ReportTargetType type, Guid id, CancellationToken cancellationToken)
    {
        switch (type)
        {
            case ReportTargetType.User:
                return new AdminReportTargetState(await db.Users.AnyAsync(u => u.Id == id, cancellationToken), null, null, null);

            case ReportTargetType.Project:
            {
                var project = await db.Projects.IgnoreQueryFilters().Where(p => p.Id == id)
                    .Select(p => new { p.SuspendedAt, p.DeletedAt }).FirstOrDefaultAsync(cancellationToken);
                return project is null
                    ? new AdminReportTargetState(false, null, null, null)
                    : new AdminReportTargetState(true, project.SuspendedAt != null, project.DeletedAt != null, null);
            }

            case ReportTargetType.Team:
            {
                var team = await db.Teams.IgnoreQueryFilters().Where(t => t.Id == id)
                    .Select(t => new { t.SuspendedAt, t.DeletedAt }).FirstOrDefaultAsync(cancellationToken);
                return team is null
                    ? new AdminReportTargetState(false, null, null, null)
                    : new AdminReportTargetState(true, team.SuspendedAt != null, team.DeletedAt != null, null);
            }

            case ReportTargetType.Message:
            {
                var message = await db.Messages.Where(m => m.Id == id)
                    .Select(m => new { m.DeletedAt }).FirstOrDefaultAsync(cancellationToken);
                return message is null
                    ? new AdminReportTargetState(false, null, null, null)
                    : new AdminReportTargetState(true, null, message.DeletedAt != null, null);
            }

            case ReportTargetType.Endorsement:
                return new AdminReportTargetState(await db.Endorsements.AnyAsync(e => e.Id == id, cancellationToken), null, null, null);

            case ReportTargetType.Showcase:
            {
                var showcase = await db.ProjectShowcases.Where(s => s.ProjectId == id)
                    .Select(s => new { s.IsPublished }).FirstOrDefaultAsync(cancellationToken);
                return showcase is null
                    ? new AdminReportTargetState(false, null, null, null)
                    : new AdminReportTargetState(true, null, null, showcase.IsPublished);
            }

            default:
                return new AdminReportTargetState(false, null, null, null);
        }
    }
}

// ---------- Review ----------

/// <summary>Admin: picks a report up (Open → InReview). Taking an InReview one moves it to the caller.</summary>
public sealed record StartReportReviewCommand(Guid ReportId) : ICommand;

public sealed class StartReportReviewCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<StartReportReviewCommand>
{
    public async ValueTask<Result> Handle(StartReportReviewCommand command, CancellationToken cancellationToken)
    {
        var report = await db.Reports.FirstOrDefaultAsync(r => r.Id == command.ReportId, cancellationToken);
        if (report is null)
            return ReportErrors.NotFound;

        var started = report.StartReview(currentUser.Id!.Value, timeProvider.GetUtcNow().UtcDateTime);
        if (started.IsFailure)
            return started;

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

// ---------- Resolve ----------

/// <summary>
/// Admin: applies <paramref name="Action"/> and resolves the report together with every other open report on the same
/// target. <see cref="ReportAction.RemoveContent"/> deletes a message or endorsement, unpublishes a showcase, suspends a
/// project or team (if the target is already gone, the reports are just closed). <see cref="ReportAction.BlockUser"/>
/// blocks the target owner's account. The reporters and the content's owner are notified.
/// </summary>
public sealed record ResolveReportCommand(Guid ReportId, ReportAction Action, string? Note) : ICommand;

internal sealed class ResolveReportCommandValidator : AbstractValidator<ResolveReportCommand>
{
    public ResolveReportCommandValidator()
    {
        RuleFor(x => x.Action).IsInEnum();
        RuleFor(x => x.Note).MaximumLength(Report.NoteMaxLength);
    }
}

public sealed class ResolveReportCommandHandler(
    IApplicationDbContext db,
    ICurrentUser currentUser,
    UserManager<User> userManager,
    IFileStorage storage,
    TimeProvider timeProvider,
    IEmailService emailService,
    ILogger<ResolveReportCommandHandler> logger) : ICommandHandler<ResolveReportCommand>
{
    public async ValueTask<Result> Handle(ResolveReportCommand command, CancellationToken cancellationToken)
    {
        var adminId = currentUser.Id!.Value;
        var now = timeProvider.GetUtcNow().UtcDateTime;

        var report = await db.Reports.FirstOrDefaultAsync(r => r.Id == command.ReportId, cancellationToken);
        if (report is null)
            return ReportErrors.NotFound;
        if (!report.IsOpen)
            return ReportErrors.AlreadyClosed;

        User? newlyBlocked = null;
        if (command.Action == ReportAction.BlockUser)
        {
            if (report.TargetOwnerId is not { } ownerId)
                return ReportErrors.ActionNotSupported;

            var wasBlocked = await db.Users.AnyAsync(u => u.Id == ownerId && u.BlockedAt != null, cancellationToken);
            var blocked = await db.BlockAccountAsync(userManager, ownerId, $"Report: {report.Reason}", now, cancellationToken);
            // An owner whose account no longer exists: nothing to block, the reports are still closed
            if (blocked.IsFailure && blocked.Error != UserErrors.NotFound)
                return blocked;
            if (blocked.IsSuccess && !wasBlocked)
                newlyBlocked = await db.Users.FirstOrDefaultAsync(u => u.Id == ownerId, cancellationToken);
        }

        // Content already gone (deleted by its owner): close the reports without telling the owner it was removed
        var (removed, storageKeys) = command.Action == ReportAction.RemoveContent && report.TargetType != ReportTargetType.User
            ? await RemoveContentAsync(report, now, cancellationToken)
            : (true, []);

        var resolved = report.Resolve(adminId, command.Action, command.Note, now, primary: removed);
        if (resolved.IsFailure)
            return resolved;

        var others = await db.Reports
            .Where(r => r.TargetType == report.TargetType && r.TargetId == report.TargetId && r.Id != report.Id &&
                        (r.Status == ReportStatus.Open || r.Status == ReportStatus.InReview))
            .ToListAsync(cancellationToken);
        foreach (var other in others)
            other.Resolve(adminId, command.Action, command.Note, now, primary: false);

        await db.SaveChangesAsync(cancellationToken);
        await storage.DeleteQuietlyAsync(storageKeys, logger, cancellationToken);
        if (newlyBlocked is not null)
            await emailService.SendAccountBlockedEmailAsync(newlyBlocked, newlyBlocked.BlockReason ?? "", logger, cancellationToken);
        return Result.Success();
    }

    /// <summary>
    /// Removes the target if it still exists. Returns whether anything changed, and the storage keys of files to delete
    /// once saved.
    /// </summary>
    private async Task<(bool Removed, List<string> StorageKeys)> RemoveContentAsync(Report report, DateTime now, CancellationToken cancellationToken)
    {
        var id = report.TargetId;
        switch (report.TargetType)
        {
            case ReportTargetType.Message:
            {
                var message = await db.Messages.Include(m => m.Attachments).FirstOrDefaultAsync(m => m.Id == id, cancellationToken);
                if (message is null || message.IsDeleted)
                    return (false, []);
                var keys = message.Attachments.Select(a => a.StorageKey).ToList();
                message.Remove(now);
                return (true, keys);
            }

            case ReportTargetType.Endorsement:
            {
                var endorsement = await db.Endorsements.FirstOrDefaultAsync(e => e.Id == id, cancellationToken);
                if (endorsement is null)
                    return (false, []);
                db.Endorsements.Remove(endorsement);
                return (true, []);
            }

            case ReportTargetType.Showcase:
            {
                var showcase = await db.ProjectShowcases.FirstOrDefaultAsync(s => s.ProjectId == id, cancellationToken);
                if (showcase is null)
                    return (false, []);
                showcase.RemoveByAdmin(now);
                return (true, []);
            }

            case ReportTargetType.Project:
            {
                var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == id, cancellationToken);
                if (project is null)
                    return (false, []);
                project.Suspend(now);
                return (true, []);
            }

            case ReportTargetType.Team:
            {
                var team = await db.Teams.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
                if (team is null)
                    return (false, []);
                team.Suspend(now);
                return (true, []);
            }

            default:
                return (false, []);
        }
    }
}

// ---------- Dismiss ----------

/// <summary>Admin: dismisses the report and every other open report on the same target. The reporters are notified.</summary>
public sealed record DismissReportCommand(Guid ReportId, string? Note) : ICommand;

internal sealed class DismissReportCommandValidator : AbstractValidator<DismissReportCommand>
{
    public DismissReportCommandValidator() => RuleFor(x => x.Note).MaximumLength(Report.NoteMaxLength);
}

public sealed class DismissReportCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<DismissReportCommand>
{
    public async ValueTask<Result> Handle(DismissReportCommand command, CancellationToken cancellationToken)
    {
        var adminId = currentUser.Id!.Value;
        var now = timeProvider.GetUtcNow().UtcDateTime;

        var report = await db.Reports.FirstOrDefaultAsync(r => r.Id == command.ReportId, cancellationToken);
        if (report is null)
            return ReportErrors.NotFound;

        var dismissed = report.Dismiss(adminId, command.Note, now);
        if (dismissed.IsFailure)
            return dismissed;

        var others = await db.Reports
            .Where(r => r.TargetType == report.TargetType && r.TargetId == report.TargetId && r.Id != report.Id &&
                        (r.Status == ReportStatus.Open || r.Status == ReportStatus.InReview))
            .ToListAsync(cancellationToken);
        foreach (var other in others)
            other.Dismiss(adminId, command.Note, now);

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

// ---------- Shared ----------

internal static class AdminPeople
{
    public static async Task<Dictionary<Guid, AdminPersonResponse>> AdminPeopleAsync(
        this IApplicationDbContext db, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
            return [];

        return await db.Users
            .Where(u => ids.Contains(u.Id))
            .Select(u => new AdminPersonResponse(u.Id, u.UserName ?? string.Empty, u.FirstName, u.LastName, u.Email ?? string.Empty))
            .ToDictionaryAsync(p => p.Id, cancellationToken);
    }
}
