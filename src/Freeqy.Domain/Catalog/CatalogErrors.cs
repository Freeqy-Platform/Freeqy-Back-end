using Freeqy.Domain.Common;

namespace Freeqy.Domain.Catalog;

public static class CatalogErrors
{
    public static readonly Error NotFound = Error.NotFound("Catalog.NotFound", "Catalog item not found.");
    public static readonly Error DuplicateName = Error.Conflict("Catalog.DuplicateName", "An item with this name already exists.");
    public static readonly Error SkillNotPending = Error.Conflict("Catalog.SkillNotPending", "Only pending skill suggestions can be approved or rejected.");
    public static readonly Error MergeIntoSelf = Error.Validation("Catalog.MergeIntoSelf", "A skill can't be merged into itself.");
    public static readonly Error MergeTargetNotApproved = Error.Validation("Catalog.MergeTargetNotApproved", "Skills can only be merged into an approved, active skill.");
    public static readonly Error TooManyPendingSuggestions = Error.Conflict("Catalog.TooManyPendingSuggestions", "You have too many skill suggestions waiting for review.");
}
