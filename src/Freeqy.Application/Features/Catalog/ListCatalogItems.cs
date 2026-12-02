using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Domain.Catalog;
using Freeqy.Domain.Common;
using Freeqy.Domain.Users;

namespace Freeqy.Application.Features.Catalog;

/// <summary>
/// Lists a catalog, sorted by name. Everyone sees active items (and only approved skills).
/// <paramref name="IncludeInactive"/> and <paramref name="SkillStatus"/> are honoured for admins only.
/// </summary>
public sealed record ListCatalogItemsQuery(
    CatalogKind Kind,
    string? Search = null,
    bool IncludeInactive = false,
    SkillStatus? SkillStatus = null,
    int Page = 1,
    int PageSize = 50) : IQuery<PagedResponse<CatalogItemResponse>>;

internal sealed class ListCatalogItemsQueryValidator : AbstractValidator<ListCatalogItemsQuery>
{
    public ListCatalogItemsQueryValidator()
    {
        RuleFor(x => x.Kind).IsInEnum();
        RuleFor(x => x.SkillStatus).IsInEnum();
        RuleFor(x => x.Search).MaximumLength(CatalogItem.NameMaxLength);
        this.ValidPaging(x => x.Page, x => x.PageSize);
    }
}

public sealed class ListCatalogItemsQueryHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : IQueryHandler<ListCatalogItemsQuery, PagedResponse<CatalogItemResponse>>
{
    public async ValueTask<Result<PagedResponse<CatalogItemResponse>>> Handle(
        ListCatalogItemsQuery query, CancellationToken cancellationToken)
    {
        var isAdmin = currentUser.IsInRole(Roles.Admin);
        var includeInactive = isAdmin && query.IncludeInactive;

        var items = db.Query(query.Kind);

        if (!includeInactive)
            items = items.Where(x => x.IsActive);

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var search = CatalogItem.Normalize(query.Search);
            items = items.Where(x => x.NormalizedName.Contains(search));
        }

        IQueryable<CatalogItemResponse> shaped;
        if (query.Kind == CatalogKind.Skills)
        {
            var status = isAdmin ? query.SkillStatus : SkillStatus.Approved;
            var skills = items.Cast<Skill>();
            if (status is not null)
                skills = skills.Where(s => s.Status == status);

            shaped = skills
                .OrderBy(s => s.Name)
                .Select(s => new CatalogItemResponse(s.Id, s.Name, s.IsActive, s.Status));
        }
        else
        {
            shaped = items
                .OrderBy(x => x.Name)
                .Select(x => new CatalogItemResponse(x.Id, x.Name, x.IsActive, null));
        }

        return await shaped.ToPagedAsync(query.Page, query.PageSize, cancellationToken);
    }
}
