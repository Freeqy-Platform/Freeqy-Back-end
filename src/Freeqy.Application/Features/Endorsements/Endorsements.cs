using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Application.Features.Moderation;
using Freeqy.Application.Features.Projects;
using Freeqy.Domain.Activities;
using Freeqy.Domain.Catalog;
using Freeqy.Domain.Common;
using Freeqy.Domain.Endorsements;
using Freeqy.Domain.Moderation;
using Freeqy.Domain.Portfolios;
using Freeqy.Domain.Projects;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Endorsements;

/// <summary>Someone named on an endorsement. Never the email or phone number.</summary>
public sealed record EndorsementPersonResponse(Guid UserId, string UserName, string FirstName, string LastName, string? PhotoUrl);

public sealed record EndorsementSkillResponse(Guid SkillId, string Name);

/// <summary>
/// An endorsement as its writer and the endorsed user see it. <paramref name="AuthorRole"/> is what the writer was in
/// the project when they wrote or last edited it. <paramref name="IsHidden"/>: the endorsed user keeps an accepted one
/// off their portfolio.
/// </summary>
public sealed record EndorsementResponse(
    Guid Id,
    Guid ProjectId,
    string ProjectName,
    EndorsementPersonResponse Author,
    EndorserRole AuthorRole,
    EndorsementPersonResponse EndorsedUser,
    string Text,
    IReadOnlyList<EndorsementSkillResponse> Skills,
    EndorsementStatus Status,
    bool IsHidden,
    DateTime CreatedAt,
    DateTime? UpdatedAt,
    DateTime? RespondedAt);

// ---------- Write ----------

/// <summary>
/// A project's Owner/Lead (with the owning team's Owner/Admins) or a supervisor endorses a current or former member, on
/// an Active or Completed project. Starts Pending; the endorsed user is notified.
/// </summary>
public sealed record WriteEndorsementCommand(Guid ProjectId, Guid EndorsedUserId, string Text, IReadOnlyList<Guid>? SkillIds) : ICommand<Guid>;

internal sealed class WriteEndorsementCommandValidator : AbstractValidator<WriteEndorsementCommand>
{
    public WriteEndorsementCommandValidator()
    {
        RuleFor(x => x.ProjectId).NotEmpty();
        RuleFor(x => x.EndorsedUserId).NotEmpty();
        this.EndorsementText(x => x.Text, x => x.SkillIds);
    }
}

public sealed class WriteEndorsementCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<WriteEndorsementCommand, Guid>
{
    public async ValueTask<Result<Guid>> Handle(WriteEndorsementCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var access = await db.LoadProjectAsync(command.ProjectId, userId, cancellationToken);
        if (access is null)
            return ProjectErrors.NotFound;

        var (project, _, actor) = access;
        if (EndorsementRules.RoleOf(actor) is null)
            return project.IsVisibleTo(actor) ? EndorsementErrors.NotAllowed : ProjectErrors.NotFound;

        var endorsedExists = await db.Users.AnyAsync(u => u.Id == command.EndorsedUserId && u.BlockedAt == null && u.AccountDeletedAt == null, cancellationToken);
        var isOrWasMember = endorsedExists && (project.IsMember(command.EndorsedUserId) ||
            await EndorsementQueries.LeftProjectAsync(db, command.ProjectId, command.EndorsedUserId, cancellationToken));

        var canWrite = EndorsementRules.CanWrite(project, actor, command.EndorsedUserId, isOrWasMember);
        if (canWrite.IsFailure)
            return canWrite.Error;

        if (project.IsSuspended)
            return ProjectErrors.Suspended;

        if (await db.IsBlockedBetweenAsync(userId, command.EndorsedUserId, cancellationToken))
            return UserBlockErrors.Blocked;

        if (await db.Endorsements.AnyAsync(e => e.ProjectId == command.ProjectId && e.AuthorId == userId &&
                                                e.EndorsedUserId == command.EndorsedUserId, cancellationToken))
            return EndorsementErrors.AlreadyExists;

        var skillIds = (command.SkillIds ?? []).Distinct().ToList();
        if (!await EndorsementQueries.SkillsUsableAsync(db, skillIds, cancellationToken))
            return EndorsementErrors.SkillNotFound;

        var endorsement = Endorsement.Create(
            command.ProjectId, userId, canWrite.Value, command.EndorsedUserId, command.Text, skillIds, timeProvider.GetUtcNow().UtcDateTime);
        db.Endorsements.Add(endorsement);
        await db.SaveChangesAsync(cancellationToken);
        return endorsement.Id;
    }
}

/// <summary>The writer rewrites it (even after leaving the project). It goes back to Pending and the endorsed user is notified.</summary>
public sealed record EditEndorsementCommand(Guid EndorsementId, string Text, IReadOnlyList<Guid>? SkillIds) : ICommand;

internal sealed class EditEndorsementCommandValidator : AbstractValidator<EditEndorsementCommand>
{
    public EditEndorsementCommandValidator()
    {
        RuleFor(x => x.EndorsementId).NotEmpty();
        this.EndorsementText(x => x.Text, x => x.SkillIds);
    }
}

public sealed class EditEndorsementCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<EditEndorsementCommand>
{
    public async ValueTask<Result> Handle(EditEndorsementCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var endorsement = await EndorsementQueries.LoadForAsync(db, command.EndorsementId, userId, cancellationToken);
        if (endorsement is null)
            return EndorsementErrors.NotFound;
        if (endorsement.AuthorId != userId)
            return EndorsementErrors.NotAuthor;

        // An edit goes back to the endorsed user for an answer, so it is a new contact
        if (await db.IsBlockedBetweenAsync(endorsement.AuthorId, endorsement.EndorsedUserId, cancellationToken))
            return UserBlockErrors.Blocked;

        // Skills it already has are kept even if an admin deactivated them since
        var skillIds = (command.SkillIds ?? []).Distinct().ToList();
        var added = skillIds.Where(id => endorsement.Skills.All(s => s.SkillId != id)).ToList();
        if (!await EndorsementQueries.SkillsUsableAsync(db, added, cancellationToken))
            return EndorsementErrors.SkillNotFound;

        var edit = endorsement.Edit(userId, command.Text, skillIds, timeProvider.GetUtcNow().UtcDateTime);
        if (edit.IsFailure)
            return edit;

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

/// <summary>Only the writer deletes an endorsement. It is gone for good.</summary>
public sealed record DeleteEndorsementCommand(Guid EndorsementId) : ICommand;

public sealed class DeleteEndorsementCommandHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : ICommandHandler<DeleteEndorsementCommand>
{
    public async ValueTask<Result> Handle(DeleteEndorsementCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var endorsement = await EndorsementQueries.LoadForAsync(db, command.EndorsementId, userId, cancellationToken);
        if (endorsement is null)
            return EndorsementErrors.NotFound;

        var canDelete = endorsement.CanDelete(userId);
        if (canDelete.IsFailure)
            return canDelete;

        db.Endorsements.Remove(endorsement);
        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

// ---------- Endorsed user ----------

/// <summary>The endorsed user accepts (it shows on their portfolio, the writer is notified) or declines a pending endorsement.</summary>
public sealed record AnswerEndorsementCommand(Guid EndorsementId, bool Accept) : ICommand;

public sealed class AnswerEndorsementCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<AnswerEndorsementCommand>
{
    public async ValueTask<Result> Handle(AnswerEndorsementCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var endorsement = await EndorsementQueries.LoadForAsync(db, command.EndorsementId, userId, cancellationToken);
        if (endorsement is null)
            return EndorsementErrors.NotFound;

        // Accepting notifies the writer; declining is still allowed
        if (command.Accept && endorsement.EndorsedUserId == userId &&
            await db.IsBlockedBetweenAsync(endorsement.AuthorId, endorsement.EndorsedUserId, cancellationToken))
            return UserBlockErrors.Blocked;

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var answer = command.Accept ? endorsement.Accept(userId, now) : endorsement.Decline(userId, now);
        if (answer.IsFailure)
            return answer;

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

/// <summary>The endorsed user keeps an accepted endorsement off their portfolio, or shows it again. Both are idempotent.</summary>
public sealed record SetEndorsementHiddenCommand(Guid EndorsementId, bool Hidden) : ICommand;

public sealed class SetEndorsementHiddenCommandHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : ICommandHandler<SetEndorsementHiddenCommand>
{
    public async ValueTask<Result> Handle(SetEndorsementHiddenCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var endorsement = await EndorsementQueries.LoadForAsync(db, command.EndorsementId, userId, cancellationToken);
        if (endorsement is null)
            return EndorsementErrors.NotFound;

        var set = endorsement.SetHidden(userId, command.Hidden);
        if (set.IsFailure)
            return set;

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

// ---------- Read ----------

/// <summary>One endorsement, for its writer or the endorsed user only (404 for anyone else).</summary>
public sealed record GetEndorsementQuery(Guid EndorsementId) : IQuery<EndorsementResponse>;

public sealed class GetEndorsementQueryHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : IQueryHandler<GetEndorsementQuery, EndorsementResponse>
{
    public async ValueTask<Result<EndorsementResponse>> Handle(GetEndorsementQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var endorsement = await EndorsementQueries.LoadForAsync(db, query.EndorsementId, userId, cancellationToken, track: false);
        if (endorsement is null)
            return EndorsementErrors.NotFound;

        return (await EndorsementReader.ToResponsesAsync(db, [endorsement], cancellationToken))[0];
    }
}

/// <summary>Endorsements written about the caller (every status, private projects included), newest first.</summary>
public sealed record ListReceivedEndorsementsQuery(EndorsementStatus? Status = null, int Page = 1, int PageSize = Paging.DefaultPageSize)
    : IQuery<PagedResponse<EndorsementResponse>>;

internal sealed class ListReceivedEndorsementsQueryValidator : AbstractValidator<ListReceivedEndorsementsQuery>
{
    public ListReceivedEndorsementsQueryValidator()
    {
        this.ValidPaging(x => x.Page, x => x.PageSize);
        RuleFor(x => x.Status).IsInEnum();
    }
}

public sealed class ListReceivedEndorsementsQueryHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : IQueryHandler<ListReceivedEndorsementsQuery, PagedResponse<EndorsementResponse>>
{
    public async ValueTask<Result<PagedResponse<EndorsementResponse>>> Handle(ListReceivedEndorsementsQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        return await EndorsementReader.PageAsync(
            db, EndorsementQueries.OnLiveProjects(db).Where(e => e.EndorsedUserId == userId), query.Status, query.Page, query.PageSize, cancellationToken);
    }
}

/// <summary>Endorsements the caller wrote (every status), newest first.</summary>
public sealed record ListWrittenEndorsementsQuery(EndorsementStatus? Status = null, int Page = 1, int PageSize = Paging.DefaultPageSize)
    : IQuery<PagedResponse<EndorsementResponse>>;

internal sealed class ListWrittenEndorsementsQueryValidator : AbstractValidator<ListWrittenEndorsementsQuery>
{
    public ListWrittenEndorsementsQueryValidator()
    {
        this.ValidPaging(x => x.Page, x => x.PageSize);
        RuleFor(x => x.Status).IsInEnum();
    }
}

public sealed class ListWrittenEndorsementsQueryHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : IQueryHandler<ListWrittenEndorsementsQuery, PagedResponse<EndorsementResponse>>
{
    public async ValueTask<Result<PagedResponse<EndorsementResponse>>> Handle(ListWrittenEndorsementsQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        return await EndorsementReader.PageAsync(
            db, EndorsementQueries.OnLiveProjects(db).Where(e => e.AuthorId == userId), query.Status, query.Page, query.PageSize, cancellationToken);
    }
}

// ---------- Shared ----------

internal static class EndorsementValidation
{
    public static void EndorsementText<T>(this AbstractValidator<T> validator, Func<T, string> text, Func<T, IReadOnlyList<Guid>?> skillIds)
    {
        validator.RuleFor(x => text(x))
            .Must(t => t is not null && t.Trim().Length is >= Endorsement.TextMinLength and <= Endorsement.TextMaxLength)
            .WithMessage($"Text must be {Endorsement.TextMinLength} to {Endorsement.TextMaxLength} characters.")
            .OverridePropertyName("Text");
        validator.RuleFor(x => skillIds(x))
            .Must(ids => ids is null || ids.Distinct().Count() <= Endorsement.MaxSkills)
            .WithMessage($"Pick at most {Endorsement.MaxSkills} skills.")
            .OverridePropertyName("SkillIds");
    }
}

internal static class EndorsementQueries
{
    /// <summary>Endorsements whose project still exists (the soft-delete filter drops deleted ones).</summary>
    public static IQueryable<Endorsement> OnLiveProjects(IApplicationDbContext db) =>
        db.Endorsements.Where(e => db.Projects.Any(p => p.Id == e.ProjectId));

    /// <summary>
    /// What a public portfolio shows: accepted, not hidden, on a live Public Active/Completed project the endorsed user
    /// didn't hide from their portfolio, by a writer who isn't blocked, and the writer and endorsed user haven't blocked
    /// each other (hidden while the block lasts). Private portfolios are the caller's concern.
    /// </summary>
    public static IQueryable<Endorsement> PubliclyShown(IApplicationDbContext db)
    {
        var statuses = PortfolioRules.ShownStatuses.ToList();
        return db.Endorsements.Where(e =>
            e.Status == EndorsementStatus.Accepted && !e.IsHidden &&
            db.Projects.Any(p => p.Id == e.ProjectId && p.Visibility == ProjectVisibility.Public && p.SuspendedAt == null && statuses.Contains(p.Status)) &&
            db.Users.Any(u => u.Id == e.AuthorId && u.BlockedAt == null) &&
            !db.UserBlocks.Any(b => (b.BlockerId == e.AuthorId && b.BlockedId == e.EndorsedUserId) ||
                                    (b.BlockerId == e.EndorsedUserId && b.BlockedId == e.AuthorId)) &&
            !db.PortfolioHiddenProjects.Any(h => h.UserId == e.EndorsedUserId && h.ProjectId == e.ProjectId));
    }

    /// <summary>The endorsement with its skills, when <paramref name="userId"/> wrote it or is endorsed by it and its project is live.</summary>
    public static async Task<Endorsement?> LoadForAsync(
        IApplicationDbContext db, Guid endorsementId, Guid userId, CancellationToken cancellationToken, bool track = true)
    {
        var query = OnLiveProjects(db).Include(e => e.Skills).Where(e => e.Id == endorsementId);
        var endorsement = await (track ? query : query.AsNoTracking()).FirstOrDefaultAsync(cancellationToken);
        return endorsement is not null && endorsement.Involves(userId) ? endorsement : null;
    }

    /// <summary>The user left the project or was removed from it at some point (from the activity log).</summary>
    public static Task<bool> LeftProjectAsync(IApplicationDbContext db, Guid projectId, Guid userId, CancellationToken cancellationToken) =>
        db.ActivityEntries.AnyAsync(e => e.ProjectId == projectId &&
                                         ((e.Type == ActivityType.MemberLeft && e.ActorId == userId) ||
                                          (e.Type == ActivityType.MemberRemoved && e.TargetUserId == userId)), cancellationToken);

    /// <summary>Every id is an approved, active skill.</summary>
    public static async Task<bool> SkillsUsableAsync(IApplicationDbContext db, IReadOnlyCollection<Guid> skillIds, CancellationToken cancellationToken) =>
        skillIds.Count == 0 ||
        await db.Skills.CountAsync(s => skillIds.Contains(s.Id) && s.Status == SkillStatus.Approved && s.IsActive, cancellationToken) == skillIds.Count;
}

internal static class EndorsementReader
{
    public static async Task<PagedResponse<EndorsementResponse>> PageAsync(
        IApplicationDbContext db, IQueryable<Endorsement> query, EndorsementStatus? status, int page, int pageSize, CancellationToken cancellationToken)
    {
        if (status is { } s)
            query = query.Where(e => e.Status == s);

        var ordered = query.AsNoTracking().Include(e => e.Skills).OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id);
        var total = await ordered.CountAsync(cancellationToken);
        var items = await ordered.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(cancellationToken);
        return new PagedResponse<EndorsementResponse>(await ToResponsesAsync(db, items, cancellationToken), page, pageSize, total);
    }

    /// <summary>Fills in names (people, project, skills) for loaded endorsements, keeping their order.</summary>
    public static async Task<List<EndorsementResponse>> ToResponsesAsync(
        IApplicationDbContext db, IReadOnlyList<Endorsement> endorsements, CancellationToken cancellationToken)
    {
        var userIds = endorsements.SelectMany(e => new[] { e.AuthorId, e.EndorsedUserId }).Distinct().ToList();
        var people = await PeopleAsync(db, userIds, cancellationToken);

        var projectIds = endorsements.Select(e => e.ProjectId).Distinct().ToList();
        var projects = await db.Projects.AsNoTracking().IgnoreQueryFilters()
            .Where(p => projectIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, p => p.Name, cancellationToken);

        var skills = await SkillNamesAsync(db, endorsements, cancellationToken);

        return endorsements.Select(e => new EndorsementResponse(
            e.Id, e.ProjectId, projects.GetValueOrDefault(e.ProjectId, string.Empty),
            people[e.AuthorId], e.AuthorRole, people[e.EndorsedUserId], e.Text,
            SkillsOf(e, skills), e.Status, e.IsHidden, e.CreatedAt, e.UpdatedAt, e.RespondedAt)).ToList();
    }

    public static async Task<Dictionary<Guid, EndorsementPersonResponse>> PeopleAsync(
        IApplicationDbContext db, IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken) =>
        await db.Users.AsNoTracking()
            .Where(u => userIds.Contains(u.Id))
            .Select(u => new EndorsementPersonResponse(u.Id, u.UserName!, u.FirstName, u.LastName, u.PhotoUrl))
            .ToDictionaryAsync(p => p.UserId, cancellationToken);

    public static async Task<Dictionary<Guid, string>> SkillNamesAsync(
        IApplicationDbContext db, IEnumerable<Endorsement> endorsements, CancellationToken cancellationToken)
    {
        var skillIds = endorsements.SelectMany(e => e.Skills.Select(s => s.SkillId)).Distinct().ToList();
        return skillIds.Count == 0
            ? []
            : await db.Skills.AsNoTracking().Where(s => skillIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.Name, cancellationToken);
    }

    public static List<EndorsementSkillResponse> SkillsOf(Endorsement e, IReadOnlyDictionary<Guid, string> names) =>
        e.Skills
            .Where(s => names.ContainsKey(s.SkillId))
            .Select(s => new EndorsementSkillResponse(s.SkillId, names[s.SkillId]))
            .OrderBy(s => s.Name)
            .ToList();
}
