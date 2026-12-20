using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Application.Features.Kanban;
using Freeqy.Domain.Activities;
using Freeqy.Domain.Common;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Activities;

/// <summary>
/// One line of a project's activity. <paramref name="Actor"/> did it; <paramref name="TargetUser"/> is the member or
/// supervisor it was done to (removals, role changes). The item ids link to the task, milestone, resource or meeting
/// while it exists; <paramref name="Title"/> is its name at the time. <paramref name="Detail"/> is a status, role or
/// resource kind depending on <paramref name="Type"/>. <paramref name="Count"/> is above 1 for merged task moves.
/// </summary>
public sealed record ActivityEntryResponse(
    Guid Id,
    Guid ProjectId,
    string ProjectName,
    ActivityType Type,
    ActivityCategory Category,
    TaskUserResponse? Actor,
    TaskUserResponse? TargetUser,
    Guid? TaskId,
    Guid? MilestoneId,
    Guid? ResourceId,
    Guid? MeetingId,
    string? Title,
    string? Detail,
    int Count,
    DateTime OccurredAt);

// ---------- Queries ----------

/// <summary>
/// A project's activity, newest first, for its members and supervisors (public outsiders 403, private 404).
/// Optional filters: <paramref name="Category"/> and <paramref name="ActorId"/>.
/// </summary>
public sealed record ListProjectActivityQuery(
    Guid ProjectId,
    ActivityCategory? Category = null,
    Guid? ActorId = null,
    int Page = 1,
    int PageSize = Paging.DefaultPageSize) : IQuery<PagedResponse<ActivityEntryResponse>>;

internal sealed class ListProjectActivityQueryValidator : AbstractValidator<ListProjectActivityQuery>
{
    public ListProjectActivityQueryValidator()
    {
        this.ValidPaging(x => x.Page, x => x.PageSize);
        RuleFor(x => x.Category).IsInEnum();
    }
}

public sealed class ListProjectActivityQueryHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : IQueryHandler<ListProjectActivityQuery, PagedResponse<ActivityEntryResponse>>
{
    public async ValueTask<Result<PagedResponse<ActivityEntryResponse>>> Handle(ListProjectActivityQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var board = await db.LoadBoardAsync(query.ProjectId, userId, cancellationToken);
        if (board is null)
            return ProjectErrors.NotFound;

        if (board.Guard(userId, ProjectErrors.NotFound) is { } denied)
            return denied;

        var entries = db.ActivityEntries.Where(e => e.ProjectId == query.ProjectId).Filter(query.Category, query.ActorId);
        return await entries.ToPageAsync(db, query.Page, query.PageSize, cancellationToken);
    }
}

/// <summary>
/// The caller's feed: the activity of every live project they are a member or supervisor of (or manage through the
/// owning team), newest first. Optional filters: <paramref name="ProjectId"/> and <paramref name="Category"/>.
/// A project the caller isn't in gives an empty page.
/// </summary>
public sealed record ListMyActivityQuery(
    Guid? ProjectId = null,
    ActivityCategory? Category = null,
    int Page = 1,
    int PageSize = Paging.DefaultPageSize) : IQuery<PagedResponse<ActivityEntryResponse>>;

internal sealed class ListMyActivityQueryValidator : AbstractValidator<ListMyActivityQuery>
{
    public ListMyActivityQueryValidator()
    {
        this.ValidPaging(x => x.Page, x => x.PageSize);
        RuleFor(x => x.Category).IsInEnum();
    }
}

public sealed class ListMyActivityQueryHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : IQueryHandler<ListMyActivityQuery, PagedResponse<ActivityEntryResponse>>
{
    public async ValueTask<Result<PagedResponse<ActivityEntryResponse>>> Handle(ListMyActivityQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;

        // Soft-deleted projects drop out here, which hides their entries
        var projectIds = db.Projects
            .Where(p =>
                p.Members.Any(m => m.UserId == userId) ||
                p.Supervisors.Any(s => s.UserId == userId) ||
                db.TeamMembers.Any(tm => tm.TeamId == p.OwnerTeamId && tm.UserId == userId &&
                                         (tm.Role == TeamRole.Owner || tm.Role == TeamRole.Admin)))
            .Select(p => p.Id);

        var entries = db.ActivityEntries.Where(e => projectIds.Contains(e.ProjectId));
        if (query.ProjectId is { } projectId)
            entries = entries.Where(e => e.ProjectId == projectId);

        return await entries.Filter(query.Category, null).ToPageAsync(db, query.Page, query.PageSize, cancellationToken);
    }
}

internal static class ActivityQueries
{
    public static IQueryable<ActivityEntry> Filter(this IQueryable<ActivityEntry> entries, ActivityCategory? category, Guid? actorId)
    {
        if (category is { } c)
            entries = entries.Where(e => e.Category == c);
        if (actorId is { } a)
            entries = entries.Where(e => e.ActorId == a);
        return entries;
    }

    public static async Task<PagedResponse<ActivityEntryResponse>> ToPageAsync(
        this IQueryable<ActivityEntry> entries, IApplicationDbContext db, int page, int pageSize, CancellationToken cancellationToken)
    {
        var total = await entries.CountAsync(cancellationToken);
        var rows = await entries
            .OrderByDescending(e => e.OccurredAt).ThenByDescending(e => e.CreatedAt)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        return new PagedResponse<ActivityEntryResponse>(await db.ToResponsesAsync(rows, cancellationToken), page, pageSize, total);
    }

    /// <summary>Responses for <paramref name="entries"/>, in that order. Users come without email or phone.</summary>
    public static async Task<List<ActivityEntryResponse>> ToResponsesAsync(
        this IApplicationDbContext db, IReadOnlyList<ActivityEntry> entries, CancellationToken cancellationToken)
    {
        if (entries.Count == 0)
            return [];

        var projectIds = entries.Select(e => e.ProjectId).Distinct().ToList();
        var projectNames = await db.Projects.IgnoreQueryFilters()
            .Where(p => projectIds.Contains(p.Id))
            .Select(p => new { p.Id, p.Name })
            .ToDictionaryAsync(p => p.Id, p => p.Name, cancellationToken);

        var userIds = entries.Select(e => e.ActorId)
            .Concat(entries.Where(e => e.TargetUserId is not null).Select(e => e.TargetUserId!.Value))
            .Distinct()
            .ToList();
        var users = await db.UserResponses(userIds).ToDictionaryAsync(u => u.UserId, cancellationToken);

        return entries.Select(e => new ActivityEntryResponse(
            e.Id,
            e.ProjectId,
            projectNames.GetValueOrDefault(e.ProjectId, string.Empty),
            e.Type,
            e.Category,
            users.GetValueOrDefault(e.ActorId),
            e.TargetUserId is { } target ? users.GetValueOrDefault(target) : null,
            e.TaskId,
            e.MilestoneId,
            e.ResourceId,
            e.MeetingId,
            e.Title,
            e.Detail,
            e.Count,
            DateTime.SpecifyKind(e.OccurredAt, DateTimeKind.Utc))).ToList();
    }
}
