using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Domain.Common;
using Freeqy.Domain.Users;

namespace Freeqy.Application.Features.Users;

/// <summary>
/// Finds people to team up with. Only confirmed, unblocked accounts are listed
/// (admins can pass <paramref name="IncludeBlocked"/> to find blocked ones).
/// </summary>
public sealed record SearchUsersQuery(
    string? Search = null,
    Guid? TrackId = null,
    Guid? SkillId = null,
    string? University = null,
    UserAvailability? Availability = null,
    bool IncludeBlocked = false,
    int Page = 1,
    int PageSize = Paging.DefaultPageSize) : IQuery<PagedResponse<UserSummaryResponse>>;

internal sealed class SearchUsersQueryValidator : AbstractValidator<SearchUsersQuery>
{
    public SearchUsersQueryValidator()
    {
        RuleFor(x => x.Search).MaximumLength(100);
        RuleFor(x => x.University).MaximumLength(200);
        RuleFor(x => x.Availability).IsInEnum();
        this.ValidPaging(x => x.Page, x => x.PageSize);
    }
}

public sealed class SearchUsersQueryHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : IQueryHandler<SearchUsersQuery, PagedResponse<UserSummaryResponse>>
{
    public async ValueTask<Result<PagedResponse<UserSummaryResponse>>> Handle(SearchUsersQuery query, CancellationToken cancellationToken)
    {
        var users = db.Users.Where(u => u.EmailConfirmed);

        if (!(query.IncludeBlocked && currentUser.IsInRole(Roles.Admin)))
            users = users.Where(u => u.BlockedAt == null);

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var term = query.Search.Trim();
            users = users.Where(u =>
                u.UserName!.Contains(term) ||
                u.FirstName.Contains(term) ||
                u.LastName.Contains(term) ||
                (u.FirstName + " " + u.LastName).Contains(term));
        }

        if (query.TrackId is not null)
            users = users.Where(u => u.TrackId == query.TrackId);

        if (query.SkillId is not null)
            users = users.Where(u => db.UserSkills.Any(us => us.UserId == u.Id && us.SkillId == query.SkillId));

        if (!string.IsNullOrWhiteSpace(query.University))
        {
            var university = query.University.Trim();
            users = users.Where(u => u.University != null && u.University.Contains(university));
        }

        if (query.Availability is not null)
            users = users.Where(u => u.Availability == query.Availability);

        return await users
            .OrderBy(u => u.FirstName).ThenBy(u => u.LastName).ThenBy(u => u.Id)
            .Select(u => new UserSummaryResponse(
                u.Id,
                u.UserName!,
                u.FirstName,
                u.LastName,
                u.PhotoUrl,
                db.Tracks.Where(t => t.Id == u.TrackId).Select(t => t.Name).FirstOrDefault(),
                u.Availability,
                u.University))
            .ToPagedAsync(query.Page, query.PageSize, cancellationToken);
    }
}
