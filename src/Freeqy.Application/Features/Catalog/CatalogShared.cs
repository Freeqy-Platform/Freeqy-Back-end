using Freeqy.Application.Abstractions.Data;
using Freeqy.Domain.Catalog;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Catalog;

/// <summary>The four admin-managed lists. They share one set of use cases.</summary>
public enum CatalogKind
{
    Tracks = 1,
    Skills = 2,
    Technologies = 3,
    Categories = 4
}

/// <param name="Status">Only set for skills.</param>
public sealed record CatalogItemResponse(Guid Id, string Name, bool IsActive, SkillStatus? Status = null)
{
    public static CatalogItemResponse From(CatalogItem item) =>
        new(item.Id, item.Name, item.IsActive, (item as Skill)?.Status);
}

internal static class CatalogSets
{
    public static IQueryable<CatalogItem> Query(this IApplicationDbContext db, CatalogKind kind) => kind switch
    {
        CatalogKind.Tracks => db.Tracks,
        CatalogKind.Skills => db.Skills,
        CatalogKind.Technologies => db.Technologies,
        CatalogKind.Categories => db.Categories,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
    };

    public static CatalogItem Add(this IApplicationDbContext db, CatalogKind kind, string name)
    {
        switch (kind)
        {
            case CatalogKind.Tracks:
                return db.Tracks.Add(Track.Create(name)).Entity;
            case CatalogKind.Skills:
                return db.Skills.Add(Skill.Create(name)).Entity;
            case CatalogKind.Technologies:
                return db.Technologies.Add(Technology.Create(name)).Entity;
            case CatalogKind.Categories:
                return db.Categories.Add(Category.Create(name)).Entity;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
    }

    public static Task<bool> NameTakenAsync(
        this IApplicationDbContext db, CatalogKind kind, string name, Guid? exceptId, CancellationToken cancellationToken)
    {
        var normalized = CatalogItem.Normalize(name);
        return db.Query(kind).AnyAsync(x => x.NormalizedName == normalized && x.Id != exceptId, cancellationToken);
    }
}
