using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Domain.Common;
using Freeqy.Domain.Openings;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Openings;

// ---------- One opening ----------

/// <summary>Anyone who can see the project or team (including anonymous callers for public hosts).</summary>
public sealed record GetOpeningQuery(Guid OpeningId) : IQuery<OpeningDetailsResponse>;

public sealed class GetOpeningQueryHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : IQueryHandler<GetOpeningQuery, OpeningDetailsResponse>
{
    public async ValueTask<Result<OpeningDetailsResponse>> Handle(GetOpeningQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id;
        if (await db.LoadOpeningAsync(query.OpeningId, userId, cancellationToken) is not ({ } opening, { } host))
            return OpeningErrors.NotFound;

        if (host.Guard(userId, OpeningErrors.NotFound) is { } denied)
            return denied;

        return await db.ToDetailsAsync(opening, host, userId, timeProvider.GetUtcNow().UtcDateTime, cancellationToken);
    }
}

// ---------- A project's or team's openings ----------

/// <summary>
/// Openings of exactly one of <paramref name="ProjectId"/> and <paramref name="TeamId"/>, newest first. By default
/// the ones taking requests; <paramref name="IncludeClosed"/> adds filled, closed and expired ones.
/// </summary>
public sealed record ListOpeningsQuery(
    Guid? ProjectId,
    Guid? TeamId,
    bool IncludeClosed = false,
    int Page = 1,
    int PageSize = Paging.DefaultPageSize) : IQuery<PagedResponse<OpeningSummaryResponse>>;

internal sealed class ListOpeningsQueryValidator : AbstractValidator<ListOpeningsQuery>
{
    public ListOpeningsQueryValidator()
    {
        this.ValidPaging(x => x.Page, x => x.PageSize);
        RuleFor(x => x).Must(x => x.ProjectId is not null ^ x.TeamId is not null).OverridePropertyName("Host");
    }
}

public sealed class ListOpeningsQueryHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : IQueryHandler<ListOpeningsQuery, PagedResponse<OpeningSummaryResponse>>
{
    public async ValueTask<Result<PagedResponse<OpeningSummaryResponse>>> Handle(ListOpeningsQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id;
        var (host, notFound) = await db.LoadHostAsync(query.ProjectId, query.TeamId, userId, cancellationToken);
        if (host is null)
            return notFound;

        if (host.Guard(userId, notFound) is { } denied)
            return denied;

        var openings = host.ProjectId is { } id
            ? db.Openings.Where(o => o.ProjectId == id)
            : db.Openings.Where(o => o.TeamId == host.TeamId);
        if (!query.IncludeClosed)
            openings = openings.TakingRequests(timeProvider.GetUtcNow().UtcDateTime);

        return await openings.ToSummaries(db, userId).ToPagedAsync(query.Page, query.PageSize, cancellationToken);
    }
}

// ---------- Browse ----------

public enum OpeningHostType
{
    Project = 1,
    Team = 2
}

/// <summary>
/// Openings taking requests across public projects (not archived) and public teams. Search runs SQL Server Full-Text
/// Search across opening title, description and host name/description.
/// </summary>
public sealed record BrowseOpeningsQuery(
    string? Search = null,
    Guid? SkillId = null,
    Guid[]? SkillIds = null,
    OpeningHostType? HostType = null,
    Guid? CategoryId = null,
    string? University = null,
    SearchSort? Sort = null,
    int Page = 1,
    int PageSize = Paging.DefaultPageSize) : IQuery<PagedResponse<OpeningSummaryResponse>>;

internal sealed class BrowseOpeningsQueryValidator : AbstractValidator<BrowseOpeningsQuery>
{
    public BrowseOpeningsQueryValidator()
    {
        this.ValidPaging(x => x.Page, x => x.PageSize);
        RuleFor(x => x.Search).MaximumLength(100);
        RuleFor(x => x.University).MaximumLength(200);
        RuleFor(x => x.HostType).IsInEnum();
        RuleFor(x => x.Sort).IsInEnum();
        RuleFor(x => x.SkillIds)
            .Must(ids => ids is null || (ids.Length <= 20 && ids.All(id => id != Guid.Empty)))
            .WithMessage("Pick up to 20 non-empty skill ids.");
    }
}

public sealed class BrowseOpeningsQueryHandler(
    IApplicationDbContext db,
    ICurrentUser currentUser,
    IFullTextSearch fullTextSearch,
    TimeProvider timeProvider)
    : IQueryHandler<BrowseOpeningsQuery, PagedResponse<OpeningSummaryResponse>>
{
    public async ValueTask<Result<PagedResponse<OpeningSummaryResponse>>> Handle(BrowseOpeningsQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id;
        var now = timeProvider.GetUtcNow().UtcDateTime;

        var openings = db.Openings
            .TakingRequests(now)
            .Where(o =>
                (o.ProjectId != null && db.Projects.Any(p =>
                    p.Id == o.ProjectId && p.Visibility == ProjectVisibility.Public && p.SuspendedAt == null && p.Status != ProjectStatus.Archived)) ||
                (o.TeamId != null && db.Teams.Any(t => t.Id == o.TeamId && t.Visibility == TeamVisibility.Public && t.SuspendedAt == null)));

        var skillIds = CollectIds(query.SkillId, query.SkillIds);
        if (skillIds.Count > 0)
            openings = openings.Where(o => o.Skills.Any(s => skillIds.Contains(s.SkillId)));

        openings = query.HostType switch
        {
            OpeningHostType.Project => openings.Where(o => o.ProjectId != null),
            OpeningHostType.Team => openings.Where(o => o.TeamId != null),
            _ => openings
        };

        if (query.CategoryId is { } categoryId)
            openings = openings.Where(o => o.ProjectId != null && db.Projects.Any(p => p.Id == o.ProjectId && p.CategoryId == categoryId));

        if (!string.IsNullOrWhiteSpace(query.University))
        {
            var university = query.University.Trim();
            openings = openings.Where(o =>
                (o.ProjectId != null && db.Projects.Any(p =>
                    p.Id == o.ProjectId && (
                        p.Members.Any(m => db.Users.Any(u => u.Id == m.UserId && u.University != null && u.University.Contains(university))) ||
                        (p.OwnerTeamId != null && db.TeamMembers.Any(tm =>
                            tm.TeamId == p.OwnerTeamId &&
                            (tm.Role == TeamRole.Owner || tm.Role == TeamRole.Admin) &&
                            db.Users.Any(u => u.Id == tm.UserId && u.University != null && u.University.Contains(university))))))) ||
                (o.TeamId != null && db.TeamMembers.Any(tm =>
                    tm.TeamId == o.TeamId &&
                    db.Users.Any(u => u.Id == tm.UserId && u.University != null && u.University.Contains(university)))));
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            if (FullTextQuery.BuildContainsCondition(query.Search) is null)
                return new PagedResponse<OpeningSummaryResponse>([], query.Page, query.PageSize, 0);

            var ranked = openings.Join(
                fullTextSearch.SearchOpenings(query.Search, now),
                o => o.Id,
                h => h.Id,
                (o, h) => new { Opening = o, h.Rank });

            var total = await ranked.CountAsync(cancellationToken);
            if (total == 0)
                return new PagedResponse<OpeningSummaryResponse>([], query.Page, query.PageSize, 0);

            var sort = query.Sort ?? SearchSort.Relevant;
            var ordered = sort == SearchSort.Newest
                ? ranked.OrderByDescending(x => x.Opening.CreatedAt).ThenByDescending(x => x.Opening.Id)
                : ranked.OrderByDescending(x => x.Rank).ThenByDescending(x => x.Opening.CreatedAt).ThenByDescending(x => x.Opening.Id);

            var pageIds = await ordered
                .Skip((query.Page - 1) * query.PageSize)
                .Take(query.PageSize)
                .Select(x => x.Opening.Id)
                .ToListAsync(cancellationToken);

            var summaries = await db.Openings
                .Where(o => pageIds.Contains(o.Id))
                .ProjectToSummaries(db, userId)
                .ToDictionaryAsync(o => o.Id, cancellationToken);

            var items = pageIds.Where(summaries.ContainsKey).Select(id => summaries[id]).ToList();
            return new PagedResponse<OpeningSummaryResponse>(items, query.Page, query.PageSize, total);
        }

        return await openings.ToSummaries(db, userId).ToPagedAsync(query.Page, query.PageSize, cancellationToken);
    }

    private static List<Guid> CollectIds(Guid? single, Guid[]? many)
    {
        var ids = new List<Guid>();
        if (single is { } s)
            ids.Add(s);
        if (many is not null)
            ids.AddRange(many);
        return ids.Distinct().ToList();
    }
}

// ---------- Requests of an opening ----------

/// <summary>Managers only. By default the pending ones; <paramref name="Status"/> picks another.</summary>
public sealed record ListJoinRequestsQuery(
    Guid OpeningId,
    JoinRequestStatus? Status = JoinRequestStatus.Pending,
    int Page = 1,
    int PageSize = Paging.DefaultPageSize) : IQuery<PagedResponse<JoinRequestResponse>>;

internal sealed class ListJoinRequestsQueryValidator : AbstractValidator<ListJoinRequestsQuery>
{
    public ListJoinRequestsQueryValidator()
    {
        this.ValidPaging(x => x.Page, x => x.PageSize);
        RuleFor(x => x.Status).IsInEnum();
    }
}

public sealed class ListJoinRequestsQueryHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : IQueryHandler<ListJoinRequestsQuery, PagedResponse<JoinRequestResponse>>
{
    public async ValueTask<Result<PagedResponse<JoinRequestResponse>>> Handle(ListJoinRequestsQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        if (await db.LoadOpeningAsync(query.OpeningId, userId, cancellationToken) is not (_, { } host))
            return OpeningErrors.NotFound;

        if (host.Guard(userId, OpeningErrors.NotFound) is { } denied)
            return denied;

        if (!host.Scope.CanManage(userId))
            return OpeningErrors.NotAllowed;

        var requests = db.JoinRequests.Where(r => r.OpeningId == query.OpeningId);
        if (query.Status is { } status)
            requests = requests.Where(r => r.Status == status);

        return await requests.ToResponses(db).ToPagedAsync(query.Page, query.PageSize, cancellationToken);
    }
}

// ---------- Mine ----------

/// <summary>The caller's requests, newest first, optionally of one status.</summary>
public sealed record ListMyJoinRequestsQuery(
    JoinRequestStatus? Status = null,
    int Page = 1,
    int PageSize = Paging.DefaultPageSize) : IQuery<PagedResponse<JoinRequestResponse>>;

internal sealed class ListMyJoinRequestsQueryValidator : AbstractValidator<ListMyJoinRequestsQuery>
{
    public ListMyJoinRequestsQueryValidator()
    {
        this.ValidPaging(x => x.Page, x => x.PageSize);
        RuleFor(x => x.Status).IsInEnum();
    }
}

public sealed class ListMyJoinRequestsQueryHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : IQueryHandler<ListMyJoinRequestsQuery, PagedResponse<JoinRequestResponse>>
{
    public async ValueTask<Result<PagedResponse<JoinRequestResponse>>> Handle(ListMyJoinRequestsQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var requests = db.JoinRequests.Where(r => r.ApplicantId == userId);
        if (query.Status is { } status)
            requests = requests.Where(r => r.Status == status);

        return await requests.ToResponses(db).ToPagedAsync(query.Page, query.PageSize, cancellationToken);
    }
}
