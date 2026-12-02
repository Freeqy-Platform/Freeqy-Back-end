using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Domain.Common;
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

        return new TeamDetailsResponse(team.Id, team.Name, team.Description, team.Visibility, team.CreatedAt, myRole, members);
    }
}

// ---------- List ----------

/// <summary>
/// Public teams matching <paramref name="Search"/>, or, with <paramref name="Mine"/>, every team the caller
/// belongs to (public or private).
/// </summary>
public sealed record ListTeamsQuery(string? Search = null, bool Mine = false, int Page = 1, int PageSize = Paging.DefaultPageSize)
    : IQuery<PagedResponse<TeamSummaryResponse>>;

internal sealed class ListTeamsQueryValidator : AbstractValidator<ListTeamsQuery>
{
    public ListTeamsQueryValidator()
    {
        RuleFor(x => x.Search).MaximumLength(Team.NameMaxLength);
        this.ValidPaging(x => x.Page, x => x.PageSize);
    }
}

public sealed class ListTeamsQueryHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : IQueryHandler<ListTeamsQuery, PagedResponse<TeamSummaryResponse>>
{
    public async ValueTask<Result<PagedResponse<TeamSummaryResponse>>> Handle(ListTeamsQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id;
        var teams = db.Teams.AsQueryable();

        teams = query.Mine && userId is not null
            ? teams.Where(t => t.Members.Any(m => m.UserId == userId))
            : teams.Where(t => t.Visibility == TeamVisibility.Public);

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var search = Team.Normalize(query.Search);
            teams = teams.Where(t => t.NormalizedName.Contains(search));
        }

        return await teams
            .OrderBy(t => t.Name)
            .Select(t => new TeamSummaryResponse(
                t.Id,
                t.Name,
                t.Description,
                t.Visibility,
                t.Members.Count,
                t.Members.Where(m => m.UserId == userId).Select(m => (TeamRole?)m.Role).FirstOrDefault()))
            .ToPagedAsync(query.Page, query.PageSize, cancellationToken);
    }
}
