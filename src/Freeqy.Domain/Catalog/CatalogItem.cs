using Freeqy.Domain.Common;

namespace Freeqy.Domain.Catalog;

/// <summary>
/// A named entry in one of the admin-managed lists (tracks, skills, technologies, categories).
/// Names are unique per list, compared case-insensitively and ignoring extra spaces.
/// Items are deactivated instead of deleted, so profiles and projects that use them keep working.
/// </summary>
public abstract class CatalogItem : Entity, IAuditable
{
    public const int NameMaxLength = 100;

    public string Name { get; private set; } = string.Empty;
    public string NormalizedName { get; private set; } = string.Empty;
    public bool IsActive { get; private set; } = true;

    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }

    protected void SetName(string name)
    {
        Name = Clean(name);
        NormalizedName = Normalize(name);
    }

    public void Rename(string name) => SetName(name);

    public void Activate() => IsActive = true;

    public void Deactivate() => IsActive = false;

    /// <summary>Trims and collapses inner whitespace: "  ASP.NET   Core " → "ASP.NET Core".</summary>
    public static string Clean(string name) =>
        string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>The key used for uniqueness and lookups.</summary>
    public static string Normalize(string name) => Clean(name).ToUpperInvariant();
}

/// <summary>A career path such as Backend or UI/UX. Seeded at startup; admins add or deactivate more.</summary>
public sealed class Track : CatalogItem
{
    private Track() { }

    public static Track Create(string name)
    {
        var track = new Track();
        track.SetName(name);
        return track;
    }

    /// <summary>The tracks seeded into an empty database.</summary>
    public static readonly IReadOnlyList<string> Defaults =
    [
        "Backend", "Frontend", "Full Stack", "Mobile", "UI/UX Design", "DevOps", "Data Science",
        "AI / Machine Learning", "Quality Assurance", "Cybersecurity", "Embedded Systems", "Game Development"
    ];
}

public sealed class Technology : CatalogItem
{
    private Technology() { }

    public static Technology Create(string name)
    {
        var technology = new Technology();
        technology.SetName(name);
        return technology;
    }
}

public sealed class Category : CatalogItem
{
    private Category() { }

    public static Category Create(string name)
    {
        var category = new Category();
        category.SetName(name);
        return category;
    }
}

public enum SkillStatus
{
    /// <summary>
    /// Suggested by a user and waiting for an admin. Users can already add it to their profile,
    /// but it only shows on public profiles and in the catalog once approved.
    /// </summary>
    Pending = 1,
    Approved = 2
}

/// <summary>
/// Skills are a curated list. Users can suggest a missing one: it is saved as <see cref="SkillStatus.Pending"/>
/// until an admin approves it, merges it into an existing skill, or rejects it.
/// </summary>
public sealed class Skill : CatalogItem
{
    private Skill() { }

    public SkillStatus Status { get; private set; }
    public Guid? SuggestedById { get; private set; }

    public bool IsApproved => Status == SkillStatus.Approved;

    public static Skill Create(string name)
    {
        var skill = new Skill { Status = SkillStatus.Approved };
        skill.SetName(name);
        return skill;
    }

    public static Skill Suggest(string name, Guid suggestedById)
    {
        var skill = new Skill { Status = SkillStatus.Pending, SuggestedById = suggestedById };
        skill.SetName(name);
        return skill;
    }

    public Result Approve()
    {
        if (IsApproved)
            return CatalogErrors.SkillNotPending;

        Status = SkillStatus.Approved;
        return Result.Success();
    }

    /// <summary>
    /// Max pending suggestions per user, so the review queue can't be flooded.
    /// </summary>
    public const int MaxPendingSuggestionsPerUser = 10;
}
