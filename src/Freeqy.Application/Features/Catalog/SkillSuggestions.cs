using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Domain.Catalog;
using Freeqy.Domain.Common;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Catalog;

// ---------- Suggest ----------

/// <summary>
/// A user asks for a skill that isn't in the list. If a skill with that name already exists (approved or
/// pending), it is returned instead of creating a duplicate. The returned id can go straight into the profile.
/// </summary>
public sealed record SuggestSkillCommand(string Name) : ICommand<CatalogItemResponse>;

internal sealed class SuggestSkillCommandValidator : AbstractValidator<SuggestSkillCommand>
{
    public SuggestSkillCommandValidator() => RuleFor(x => x.Name).CatalogName();
}

public sealed class SuggestSkillCommandHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : ICommandHandler<SuggestSkillCommand, CatalogItemResponse>
{
    public async ValueTask<Result<CatalogItemResponse>> Handle(SuggestSkillCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var normalized = CatalogItem.Normalize(command.Name);

        var existing = await db.Skills.FirstOrDefaultAsync(s => s.NormalizedName == normalized, cancellationToken);
        if (existing is not null)
            return existing.IsActive ? CatalogItemResponse.From(existing) : CatalogErrors.NotFound;

        var pending = await db.Skills.CountAsync(
            s => s.SuggestedById == userId && s.Status == SkillStatus.Pending, cancellationToken);
        if (pending >= Skill.MaxPendingSuggestionsPerUser)
            return CatalogErrors.TooManyPendingSuggestions;

        var skill = db.Skills.Add(Skill.Suggest(command.Name, userId)).Entity;
        await db.SaveChangesAsync(cancellationToken);

        return CatalogItemResponse.From(skill);
    }
}

// ---------- Approve ----------

public sealed record ApproveSkillCommand(Guid SkillId) : ICommand<CatalogItemResponse>;

public sealed class ApproveSkillCommandHandler(IApplicationDbContext db)
    : ICommandHandler<ApproveSkillCommand, CatalogItemResponse>
{
    public async ValueTask<Result<CatalogItemResponse>> Handle(ApproveSkillCommand command, CancellationToken cancellationToken)
    {
        var skill = await db.Skills.FirstOrDefaultAsync(s => s.Id == command.SkillId, cancellationToken);
        if (skill is null)
            return CatalogErrors.NotFound;

        var approved = skill.Approve();
        if (approved.IsFailure)
            return approved.Error;

        await db.SaveChangesAsync(cancellationToken);
        return CatalogItemResponse.From(skill);
    }
}

// ---------- Reject ----------

/// <summary>Deletes a pending suggestion and removes it from every profile that already added it.</summary>
public sealed record RejectSkillCommand(Guid SkillId) : ICommand;

public sealed class RejectSkillCommandHandler(IApplicationDbContext db) : ICommandHandler<RejectSkillCommand>
{
    public async ValueTask<Result> Handle(RejectSkillCommand command, CancellationToken cancellationToken)
    {
        var skill = await db.Skills.FirstOrDefaultAsync(s => s.Id == command.SkillId, cancellationToken);
        if (skill is null)
            return CatalogErrors.NotFound;

        if (skill.IsApproved)
            return CatalogErrors.SkillNotPending;

        // UserSkills cascade with the skill
        db.Skills.Remove(skill);
        await db.SaveChangesAsync(cancellationToken);

        return Result.Success();
    }
}

// ---------- Merge ----------

/// <summary>
/// Folds a skill (usually a pending duplicate such as "ReactJS") into an approved one ("React"):
/// every profile that had the source gets the target instead, then the source is deleted.
/// </summary>
public sealed record MergeSkillCommand(Guid SkillId, Guid TargetSkillId) : ICommand<CatalogItemResponse>;

public sealed class MergeSkillCommandHandler(IApplicationDbContext db)
    : ICommandHandler<MergeSkillCommand, CatalogItemResponse>
{
    public async ValueTask<Result<CatalogItemResponse>> Handle(MergeSkillCommand command, CancellationToken cancellationToken)
    {
        if (command.SkillId == command.TargetSkillId)
            return CatalogErrors.MergeIntoSelf;

        var skills = await db.Skills
            .Where(s => s.Id == command.SkillId || s.Id == command.TargetSkillId)
            .ToListAsync(cancellationToken);

        var source = skills.FirstOrDefault(s => s.Id == command.SkillId);
        var target = skills.FirstOrDefault(s => s.Id == command.TargetSkillId);
        if (source is null || target is null)
            return CatalogErrors.NotFound;

        if (!target.IsApproved || !target.IsActive)
            return CatalogErrors.MergeTargetNotApproved;

        var sourceLinks = await db.UserSkills.Where(us => us.SkillId == source.Id).ToListAsync(cancellationToken);
        var sourceUserIds = sourceLinks.Select(l => l.UserId).ToList();
        var alreadyHaveTarget = await db.UserSkills
            .Where(us => us.SkillId == target.Id && sourceUserIds.Contains(us.UserId))
            .Select(us => us.UserId)
            .ToListAsync(cancellationToken);

        db.UserSkills.RemoveRange(sourceLinks);
        db.UserSkills.AddRange(sourceUserIds.Except(alreadyHaveTarget).Select(userId => Domain.Users.UserSkill.Create(userId, target.Id)));

        // Openings only take approved skills, but an approved skill can be merged too
        var openingLinks = await db.OpeningSkills.Where(os => os.SkillId == source.Id).ToListAsync(cancellationToken);
        var openingIds = openingLinks.Select(l => l.OpeningId).ToList();
        var openingsWithTarget = await db.OpeningSkills
            .Where(os => os.SkillId == target.Id && openingIds.Contains(os.OpeningId))
            .Select(os => os.OpeningId)
            .ToListAsync(cancellationToken);
        db.OpeningSkills.RemoveRange(openingLinks);
        db.OpeningSkills.AddRange(openingIds.Except(openingsWithTarget).Select(id => Domain.Openings.OpeningSkill.Create(id, target.Id)));

        // Endorsements too
        var endorsementLinks = await db.EndorsementSkills.Where(es => es.SkillId == source.Id).ToListAsync(cancellationToken);
        var endorsementIds = endorsementLinks.Select(l => l.EndorsementId).ToList();
        var endorsementsWithTarget = await db.EndorsementSkills
            .Where(es => es.SkillId == target.Id && endorsementIds.Contains(es.EndorsementId))
            .Select(es => es.EndorsementId)
            .ToListAsync(cancellationToken);
        db.EndorsementSkills.RemoveRange(endorsementLinks);
        db.EndorsementSkills.AddRange(endorsementIds.Except(endorsementsWithTarget)
            .Select(id => Domain.Endorsements.EndorsementSkill.Create(id, target.Id)));

        db.Skills.Remove(source);

        await db.SaveChangesAsync(cancellationToken);
        return CatalogItemResponse.From(target);
    }
}
