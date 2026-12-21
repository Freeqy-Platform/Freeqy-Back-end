using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Domain.Common;
using Freeqy.Domain.Openings;
using Freeqy.Domain.Teams;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Teams;

// ---------- Details ----------

/// <summary>A team with its members. Private teams are "not found" for non-members.</summary>
public sealed record GetTeamQuery(Guid TeamId) : IQuery<TeamDetailsResponse>;

public sealed class GetTeamQueryHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : IQueryHandler<GetTeamQuery, TeamDetailsResponse>
{
    public async ValueTask<Result<TeamDetailsResponse>> Handle(GetTeamQuery query, CancellationToken cancellationToken)
    {
        var team = await db.Teams.AsNoTracking().Include(t => t.Members)
            .FirstOrDefaultAsync(t => t.Id == query.TeamId, cancellationToken);

        if (team is null || !team.IsVisibleTo(currentUser.Id))
            return TeamErrors.NotFound;

        var myRole = currentUser.Id is { } id ? team.MemberOf(id)?.Role : null;
        var members = await db.MembersAsync(team.Id, cancellationToken);

        return new TeamDetailsResponse(team.Id, team.Name, team.Description, team.Visibility, team.CreatedAt, myRole, members, team.IsSuspended);
    }
}

// ---------- List ----------

/// <summary>
/// Public teams matching the filters, or, with <paramref name="Mine"/>, every team the caller belongs to (public or
/// private). Search runs SQL Server Full-Text Search across team name, description and taking-requests openings.
/// </summary>
public sealed record ListTeamsQuery(
    string? Search = null,
    Guid[]? SkillIds = null,
    string? University = null,
    bool HasOpenings = false,
    bool Mine = false,
    SearchSort? Sort = null,
    int Page = 1,
    int PageSize = Paging.DefaultPageSize)
    : IQuery<PagedResponse<TeamSummaryResponse>>;

internal sealed class ListTeamsQueryValidator : AbstractValidator<ListTeamsQuery>
{
    public ListTeamsQueryValidator()
    {
        RuleFor(x => x.Search).MaximumLength(Team.NameMaxLength);
        RuleFor(x => x.University).MaximumLength(200);
        RuleFor(x => x.Sort).IsInEnum();
        RuleFor(x => x.SkillIds)
            .Must(ids => ids is null || (ids.Length <= 20 && ids.All(id => id != Guid.Empty)))
            .WithMessage("Pick up to 20 non-empty skill ids.");
        this.ValidPaging(x => x.Page, x => x.PageSize);
    }
}

public sealed class ListTeamsQueryHandler(
    IApplicationDbContext db,
    ICurrentUser currentUser,
    IFullTextSearch fullTextSearch,
    TimeProvider timeProvider)
    : IQueryHandler<ListTeamsQuery, PagedResponse<TeamSummaryResponse>>
{
    public async ValueTask<Result<PagedResponse<TeamSummaryResponse>>> Handle(ListTeamsQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id;
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var teams = db.Teams.AsQueryable();

        teams = query.Mine && userId is not null
            ? teams.Where(t => t.Members.Any(m => m.UserId == userId))
            : teams.Where(t => t.Visibility == TeamVisibility.Public && t.SuspendedAt == null);

        var skillIds = query.SkillIds?.Distinct().ToList() ?? [];
        if (skillIds.Count > 0)
        {
            teams = teams.Where(t => db.Openings.Any(o =>
                o.TeamId == t.Id &&
                o.Status == OpeningStatus.Open &&
                (o.ClosesAt == null || o.ClosesAt > now) &&
                o.Skills.Any(s => skillIds.Contains(s.SkillId))));
        }

        if (query.HasOpenings)
        {
            teams = teams.Where(t => db.Openings.Any(o =>
                o.TeamId == t.Id &&
                o.Status == OpeningStatus.Open &&
                (o.ClosesAt == null || o.ClosesAt > now)));
        }

        if (!string.IsNullOrWhiteSpace(query.University))
        {
            var university = query.University.Trim();
            teams = teams.Where(t =>
                t.Members.Any(m => db.Users.Any(u => u.Id == m.UserId && u.University != null && u.University.Contains(university))));
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            if (FullTextQuery.BuildContainsCondition(query.Search) is null)
                return new PagedResponse<TeamSummaryResponse>([], query.Page, query.PageSize, 0);

            var ranked = teams.Join(
                fullTextSearch.SearchTeams(query.Search, now),
                t => t.Id,
                h => h.Id,
                (t, h) => new { Team = t, h.Rank });

            var total = await ranked.CountAsync(cancellationToken);
            if (total == 0)
                return new PagedResponse<TeamSummaryResponse>([], query.Page, query.PageSize, 0);

            var sort = query.Sort ?? SearchSort.Relevant;
            var ordered = sort == SearchSort.Newest
                ? ranked.OrderByDescending(x => x.Team.CreatedAt).ThenByDescending(x => x.Team.Id)
                : ranked.OrderByDescending(x => x.Rank).ThenByDescending(x => x.Team.CreatedAt).ThenByDescending(x => x.Team.Id);

            var pageIds = await ordered
                .Skip((query.Page - 1) * query.PageSize)
                .Take(query.PageSize)
                .Select(x => x.Team.Id)
                .ToListAsync(cancellationToken);

            var summaries = await ToSummaries(db.Teams.Where(t => pageIds.Contains(t.Id)), userId)
                .ToDictionaryAsync(t => t.Id, cancellationToken);

            var items = pageIds.Where(summaries.ContainsKey).Select(id => summaries[id]).ToList();
            return new PagedResponse<TeamSummaryResponse>(items, query.Page, query.PageSize, total);
        }

        return await ToSummaries(teams.OrderByDescending(t => t.CreatedAt).ThenByDescending(t => t.Id), userId)
            .ToPagedAsync(query.Page, query.PageSize, cancellationToken);
    }

    private static IQueryable<TeamSummaryResponse> ToSummaries(IQueryable<Team> teams, Guid? userId) =>
        teams.Select(t => new TeamSummaryResponse(
            t.Id,
            t.Name,
            t.Description,
            t.Visibility,
            t.Members.Count,
            userId == null
                ? null
                : t.Members.Where(m => m.UserId == userId).Select(m => (TeamRole?)m.Role).FirstOrDefault()));
}
