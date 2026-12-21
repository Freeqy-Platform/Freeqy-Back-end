using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Application.Features.Moderation;
using Freeqy.Domain.Catalog;
using Freeqy.Domain.Common;
using Freeqy.Domain.Users;

namespace Freeqy.Application.Features.Users;

/// <summary>
/// Finds people to team up with. Only confirmed, unblocked accounts are listed (admins can pass
/// <paramref name="IncludeBlocked"/> to find blocked ones). Users marked <see cref="UserAvailability.NotLookingForProjects"/>
/// are excluded by default unless <paramref name="Availability"/> asks for them explicitly. Users the caller blocked or
/// was blocked by are left out.
/// </summary>
public sealed record SearchUsersQuery(
    string? Search = null,
    Guid? TrackId = null,
    Guid? SkillId = null,
    Guid[]? SkillIds = null,
    string? University = null,
    string? Faculty = null,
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
        RuleFor(x => x.Faculty).MaximumLength(200);
        RuleFor(x => x.Availability).IsInEnum();
        RuleFor(x => x.SkillIds)
            .Must(ids => ids is null || (ids.Length <= 20 && ids.All(id => id != Guid.Empty)))
            .WithMessage("Pick up to 20 non-empty skill ids.");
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

        if (currentUser.Id is { } me)
        {
            var blocked = db.BlockedWith(me);
            users = users.Where(u => !blocked.Contains(u.Id));
        }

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

        var skillIds = CollectIds(query.SkillId, query.SkillIds);
        if (skillIds.Count > 0)
        {
            users = users.Where(u => db.UserSkills.Any(us =>
                us.UserId == u.Id &&
                skillIds.Contains(us.SkillId) &&
                db.Skills.Any(s => s.Id == us.SkillId && s.Status == SkillStatus.Approved)));
        }

        if (!string.IsNullOrWhiteSpace(query.University))
        {
            var university = query.University.Trim();
            users = users.Where(u => u.University != null && u.University.Contains(university));
        }

        if (!string.IsNullOrWhiteSpace(query.Faculty))
        {
            var faculty = query.Faculty.Trim();
            users = users.Where(u => u.Faculty != null && u.Faculty.Contains(faculty));
        }

        if (query.Availability is { } availability)
            users = users.Where(u => u.Availability == availability);
        else
            users = users.Where(u => u.Availability != UserAvailability.NotLookingForProjects);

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
