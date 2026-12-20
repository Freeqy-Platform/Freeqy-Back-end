using Freeqy.Domain.Common;
using Freeqy.Domain.Projects;

namespace Freeqy.Domain.Endorsements;

public enum EndorsementStatus
{
    /// <summary>Waiting for the endorsed user. Only the writer and the endorsed user see it.</summary>
    Pending = 1,

    /// <summary>Shown on the portfolio (unless hidden or on a project the portfolio doesn't show).</summary>
    Accepted = 2,

    Declined = 3
}

/// <summary>What the writer was in the project when they wrote (or last edited) the endorsement.</summary>
public enum EndorserRole
{
    Owner = 1,
    Lead = 2,
    Supervisor = 3
}

/// <summary>A new endorsement, or an edited one that went back to Pending.</summary>
public sealed record EndorsementSubmitted(Guid EndorsementId, Guid ProjectId, Guid AuthorId, Guid EndorsedUserId, bool IsEdit) : IDomainEvent;

public sealed record EndorsementAccepted(Guid EndorsementId, Guid ProjectId, Guid AuthorId, Guid EndorsedUserId) : IDomainEvent;

public static class EndorsementErrors
{
    public static readonly Error NotFound = Error.NotFound("Endorsement.NotFound", "Endorsement not found.");
    public static readonly Error NotAllowed = Error.Forbidden("Endorsement.NotAllowed", "Only the project's Owner, Leads and supervisors can endorse its members.");
    public static readonly Error NotAuthor = Error.Forbidden("Endorsement.NotAuthor", "Only the person who wrote the endorsement can change it.");
    public static readonly Error NotEndorsedUser = Error.Forbidden("Endorsement.NotEndorsedUser", "Only the endorsed user can answer or hide the endorsement.");
    public static readonly Error CannotEndorseSelf = Error.Validation("Endorsement.CannotEndorseSelf", "You can't endorse yourself.");
    public static readonly Error MemberNotFound = Error.NotFound("Endorsement.MemberNotFound", "This user isn't and wasn't a member of the project.");
    public static readonly Error ProjectNotEligible = Error.Conflict("Endorsement.ProjectNotEligible", "Endorsements are only written on Active or Completed projects.");
    public static readonly Error AlreadyExists = Error.Conflict("Endorsement.AlreadyExists", "You already endorsed this user on this project. Edit that endorsement instead.");
    public static readonly Error NotPending = Error.Conflict("Endorsement.NotPending", "This endorsement was already answered.");
    public static readonly Error NotAccepted = Error.Conflict("Endorsement.NotAccepted", "Only accepted endorsements can be hidden or shown.");
    public static readonly Error SkillNotFound = Error.Validation("Endorsement.SkillNotFound", "One or more skills don't exist, aren't approved or aren't active.");
}

/// <summary>
/// One person vouching for a member's work on a project. Rules:
/// <list type="bullet">
/// <item>Written by a project manager (Owner/Lead, with the owning team's Owner/Admins) or a supervisor, on an Active
/// or Completed project, about a current or former member (<see cref="EndorsementRules"/>).</item>
/// <item>One per writer, endorsed user and project. Text 20 to 1000 characters, up to 3 catalog skills.</item>
/// <item>Starts Pending. The endorsed user accepts or declines; an accepted one can be hidden and shown again.</item>
/// <item>The writer edits it (back to Pending, not hidden) or deletes it (hard delete) at any time, even after leaving.</item>
/// </list>
/// </summary>
public sealed class Endorsement : Entity
{
    public const int TextMinLength = 20;
    public const int TextMaxLength = 1000;
    public const int MaxSkills = 3;

    private readonly List<EndorsementSkill> _skills = [];

    private Endorsement() { }

    public Guid ProjectId { get; private set; }
    public Guid AuthorId { get; private set; }
    public Guid EndorsedUserId { get; private set; }
    public EndorserRole AuthorRole { get; private set; }
    public string Text { get; private set; } = string.Empty;
    public EndorsementStatus Status { get; private set; }

    /// <summary>Set by the endorsed user on an accepted endorsement to keep it off their portfolio.</summary>
    public bool IsHidden { get; private set; }

    public DateTime CreatedAt { get; private set; }
    public DateTime? UpdatedAt { get; private set; }
    public DateTime? RespondedAt { get; private set; }

    public IReadOnlyCollection<EndorsementSkill> Skills => _skills.AsReadOnly();

    public static Endorsement Create(
        Guid projectId, Guid authorId, EndorserRole authorRole, Guid endorsedUserId, string text, IEnumerable<Guid> skillIds, DateTime now)
    {
        var endorsement = new Endorsement
        {
            ProjectId = projectId,
            AuthorId = authorId,
            EndorsedUserId = endorsedUserId,
            AuthorRole = authorRole,
            Text = text.Trim(),
            Status = EndorsementStatus.Pending,
            CreatedAt = now
        };
        endorsement.SetSkills(skillIds);
        endorsement.Raise(new EndorsementSubmitted(endorsement.Id, projectId, authorId, endorsedUserId, IsEdit: false));
        return endorsement;
    }

    /// <summary>The writer rewrites it. It goes back to Pending (and visible once accepted again).</summary>
    public Result Edit(Guid userId, string text, IEnumerable<Guid> skillIds, DateTime now)
    {
        if (userId != AuthorId)
            return EndorsementErrors.NotAuthor;

        Text = text.Trim();
        SetSkills(skillIds);
        Status = EndorsementStatus.Pending;
        IsHidden = false;
        RespondedAt = null;
        UpdatedAt = now;
        Raise(new EndorsementSubmitted(Id, ProjectId, AuthorId, EndorsedUserId, IsEdit: true));
        return Result.Success();
    }

    public Result Accept(Guid userId, DateTime now)
    {
        var check = Answerable(userId);
        if (check.IsFailure)
            return check;

        Status = EndorsementStatus.Accepted;
        RespondedAt = now;
        Raise(new EndorsementAccepted(Id, ProjectId, AuthorId, EndorsedUserId));
        return Result.Success();
    }

    public Result Decline(Guid userId, DateTime now)
    {
        var check = Answerable(userId);
        if (check.IsFailure)
            return check;

        Status = EndorsementStatus.Declined;
        RespondedAt = now;
        return Result.Success();
    }

    /// <summary>Hides (<paramref name="hidden"/> true) or shows an accepted endorsement. Doing it twice is fine.</summary>
    public Result SetHidden(Guid userId, bool hidden)
    {
        if (userId != EndorsedUserId)
            return EndorsementErrors.NotEndorsedUser;
        if (Status != EndorsementStatus.Accepted)
            return EndorsementErrors.NotAccepted;

        IsHidden = hidden;
        return Result.Success();
    }

    /// <summary>Only the writer deletes it.</summary>
    public Result CanDelete(Guid userId) => userId == AuthorId ? Result.Success() : EndorsementErrors.NotAuthor;

    public bool Involves(Guid userId) => userId == AuthorId || userId == EndorsedUserId;

    private Result Answerable(Guid userId) =>
        userId != EndorsedUserId ? EndorsementErrors.NotEndorsedUser
        : Status != EndorsementStatus.Pending ? EndorsementErrors.NotPending
        : Result.Success();

    private void SetSkills(IEnumerable<Guid> skillIds)
    {
        var ids = skillIds.Distinct().ToList();
        if (ids.Count > MaxSkills)
            throw new ArgumentException($"An endorsement has at most {MaxSkills} skills.", nameof(skillIds));

        _skills.RemoveAll(s => !ids.Contains(s.SkillId));
        foreach (var id in ids.Where(id => _skills.All(s => s.SkillId != id)))
            _skills.Add(new EndorsementSkill(Id, id));
    }
}

public sealed class EndorsementSkill
{
    private EndorsementSkill() { }

    internal EndorsementSkill(Guid endorsementId, Guid skillId)
    {
        EndorsementId = endorsementId;
        SkillId = skillId;
    }

    public Guid EndorsementId { get; private set; }
    public Guid SkillId { get; private set; }

    /// <summary>Used when an admin merges the skill into another one.</summary>
    public static EndorsementSkill Create(Guid endorsementId, Guid skillId) => new(endorsementId, skillId);
}

/// <summary>Who may write an endorsement, and on which projects.</summary>
public static class EndorsementRules
{
    public static readonly ProjectStatus[] EligibleStatuses = [ProjectStatus.Active, ProjectStatus.Completed];

    /// <summary>The writer's role, or null when <paramref name="actor"/> can't endorse (members, outsiders).</summary>
    public static EndorserRole? RoleOf(ProjectActor actor) => actor switch
    {
        { Role: ProjectRole.Owner } => EndorserRole.Owner,
        { Role: ProjectRole.Lead } => EndorserRole.Lead,
        { IsSupervisor: true } => EndorserRole.Supervisor,
        _ => null
    };

    /// <summary>
    /// Checks a new endorsement. <paramref name="isOrWasMember"/>: the endorsed user is a member now or left (the log
    /// says so).
    /// </summary>
    public static Result<EndorserRole> CanWrite(Project project, ProjectActor actor, Guid endorsedUserId, bool isOrWasMember)
    {
        if (RoleOf(actor) is not { } role)
            return EndorsementErrors.NotAllowed;
        if (endorsedUserId == actor.UserId)
            return EndorsementErrors.CannotEndorseSelf;
        if (!EligibleStatuses.Contains(project.Status))
            return EndorsementErrors.ProjectNotEligible;
        if (!isOrWasMember)
            return EndorsementErrors.MemberNotFound;
        return role;
    }
}
