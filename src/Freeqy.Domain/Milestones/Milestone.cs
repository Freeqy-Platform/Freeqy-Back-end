using Freeqy.Domain.Common;
using Freeqy.Domain.Kanban;

namespace Freeqy.Domain.Milestones;

/// <summary>
/// Planned → InProgress → Submitted → Approved, or ChangesRequested (then submitted again). Managers reopen an
/// Approved or Submitted milestone back to InProgress.
/// </summary>
public enum MilestoneStatus
{
    Planned = 1,
    InProgress = 2,
    Submitted = 3,
    ChangesRequested = 4,
    Approved = 5
}

public sealed record MilestoneCreated(Guid MilestoneId, Guid ProjectId, Guid CreatedById, string Title) : IDomainEvent;

public sealed record MilestoneStarted(Guid MilestoneId, Guid ProjectId, Guid StartedById) : IDomainEvent;

/// <summary>A manager took a Submitted or Approved milestone back to InProgress.</summary>
public sealed record MilestoneReopened(Guid MilestoneId, Guid ProjectId, Guid ReopenedById) : IDomainEvent;

public sealed record MilestoneSubmitted(Guid MilestoneId, Guid ProjectId, Guid SubmittedById) : IDomainEvent;

/// <param name="Approved">True for an approval, false when changes were requested.</param>
public sealed record MilestoneReviewed(Guid MilestoneId, Guid ProjectId, Guid ReviewedById, bool Approved, string? Comment) : IDomainEvent;

public sealed record MilestoneDueSoon(Guid MilestoneId, Guid ProjectId) : IDomainEvent;

/// <summary>A link handed in for a milestone (the SRS document, the demo video...).</summary>
public sealed record MilestoneDeliverableInput(string Title, string Url);

/// <summary>The editable part of a milestone. <paramref name="Deliverables"/> null keeps the current ones.</summary>
public sealed record MilestoneDetails(string Title, string? Description, DateOnly? DueDate, IReadOnlyList<MilestoneDeliverableInput>? Deliverables = null);

/// <summary>
/// A step of a project (Proposal, SRS, Demo...). Rules:
/// <list type="bullet">
/// <item>Project managers create, edit, delete, start, submit and reopen milestones.</item>
/// <item>Supervisors and managers approve a submitted milestone or request changes (with a comment).</item>
/// <item>Members and supervisors read them and comment. Archived or Completed projects make them read-only.</item>
/// </list>
/// The project scope is the board's (<see cref="BoardScope"/>), which carries members, managers and supervisors.
/// </summary>
public sealed class Milestone : Entity, IAuditable
{
    public const int TitleMaxLength = 200;
    public const int DescriptionMaxLength = 2000;
    public const int MaxDeliverables = 10;
    public const int DeliverableTitleMaxLength = 100;
    public const int DeliverableUrlMaxLength = 500;

    /// <summary>Per project. Checked by the handler, which counts them.</summary>
    public const int MaxPerProject = 30;

    /// <summary>Added, in this order and without dates, when a Graduation project is created.</summary>
    public static readonly IReadOnlyList<string> GraduationTemplate =
        ["Proposal", "SRS", "Design", "Implementation", "Documentation", "Demo", "Defense"];

    private readonly List<MilestoneDeliverable> _deliverables = [];

    private Milestone() { }

    public Guid ProjectId { get; private set; }
    public string Title { get; private set; } = string.Empty;
    public string? Description { get; private set; }
    public DateOnly? DueDate { get; private set; }
    public MilestoneStatus Status { get; private set; }

    /// <summary>Order among the project's milestones (creation order; the template keeps its sequence).</summary>
    public int Position { get; private set; }

    public DateTime? SubmittedAt { get; private set; }
    public DateTime? ReviewedAt { get; private set; }
    public Guid? ReviewedById { get; private set; }
    public DateTime? ReminderSentAt { get; private set; }

    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }

    public IReadOnlyCollection<MilestoneDeliverable> Deliverables => _deliverables.AsReadOnly();

    public bool IsDone => Status == MilestoneStatus.Approved;

    /// <param name="lastPosition">The highest position among the project's milestones (-1 when none).</param>
    public static Result<Milestone> Create(BoardScope scope, Guid actorId, MilestoneDetails details, int lastPosition)
    {
        if (Guard(scope, actorId) is { } denied)
            return denied;

        var milestone = new Milestone { ProjectId = scope.ProjectId, Status = MilestoneStatus.Planned, Position = lastPosition + 1 };
        milestone.SetDetails(details);
        milestone.Raise(new MilestoneCreated(milestone.Id, milestone.ProjectId, actorId, milestone.Title));
        return milestone;
    }

    /// <summary>The Graduation template for a project just created (no permission check: the creator manages it).</summary>
    public static IReadOnlyList<Milestone> ForGraduation(Guid projectId) =>
        GraduationTemplate
            .Select((title, index) => new Milestone { ProjectId = projectId, Title = title, Status = MilestoneStatus.Planned, Position = index })
            .ToList();

    public Result Update(BoardScope scope, Guid actorId, MilestoneDetails details)
    {
        if (Guard(scope, actorId) is { } denied)
            return denied;

        if (details.DueDate != DueDate)
            ReminderSentAt = null;

        SetDetails(details);
        return Result.Success();
    }

    public Result Delete(BoardScope scope, Guid actorId) =>
        Guard(scope, actorId) is { } denied ? denied : Result.Success();

    public Result Start(BoardScope scope, Guid actorId)
    {
        if (Guard(scope, actorId) is { } denied)
            return denied;

        if (Status != MilestoneStatus.Planned)
            return MilestoneErrors.InvalidTransition;

        Status = MilestoneStatus.InProgress;
        Raise(new MilestoneStarted(Id, ProjectId, actorId));
        return Result.Success();
    }

    /// <summary>Hands the milestone in for review, from Planned, InProgress or ChangesRequested.</summary>
    public Result Submit(BoardScope scope, Guid actorId, DateTime now)
    {
        if (Guard(scope, actorId) is { } denied)
            return denied;

        if (Status is MilestoneStatus.Submitted or MilestoneStatus.Approved)
            return MilestoneErrors.InvalidTransition;

        Status = MilestoneStatus.Submitted;
        SubmittedAt = now;
        Raise(new MilestoneSubmitted(Id, ProjectId, actorId));
        return Result.Success();
    }

    /// <summary>
    /// A supervisor or a manager approves a submitted milestone, or requests changes (which needs a comment).
    /// </summary>
    public Result Review(BoardScope scope, Guid actorId, bool approve, string? comment, DateTime now)
    {
        if (!scope.CanRead(actorId))
            return TaskErrors.NotAllowed;

        if (!scope.IsSupervisor(actorId) && !scope.CanManage(actorId))
            return MilestoneErrors.CannotReview;

        if (scope.IsReadOnly)
            return TaskErrors.BoardReadOnly;

        if (Status != MilestoneStatus.Submitted)
            return MilestoneErrors.NotSubmitted;

        if (!approve && string.IsNullOrWhiteSpace(comment))
            return MilestoneErrors.CommentRequired;

        Status = approve ? MilestoneStatus.Approved : MilestoneStatus.ChangesRequested;
        ReviewedAt = now;
        ReviewedById = actorId;
        Raise(new MilestoneReviewed(Id, ProjectId, actorId, approve, string.IsNullOrWhiteSpace(comment) ? null : comment.Trim()));
        return Result.Success();
    }

    /// <summary>Managers take a Submitted or Approved milestone back to InProgress.</summary>
    public Result Reopen(BoardScope scope, Guid actorId)
    {
        if (Guard(scope, actorId) is { } denied)
            return denied;

        if (Status is not (MilestoneStatus.Submitted or MilestoneStatus.Approved))
            return MilestoneErrors.InvalidTransition;

        Status = MilestoneStatus.InProgress;
        ReviewedAt = null;
        ReviewedById = null;
        Raise(new MilestoneReopened(Id, ProjectId, actorId));
        return Result.Success();
    }

    /// <summary>
    /// Marks the reminder as sent when an unapproved milestone is due (by the end of its due date, UTC) within
    /// <paramref name="lead"/>. Returns false when no reminder is due.
    /// </summary>
    public bool SendReminderIfDue(DateTime now, TimeSpan lead)
    {
        if (IsDone || DueDate is not { } date || ReminderSentAt is not null)
            return false;

        var dueAt = date.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        if (dueAt <= now || dueAt > now + lead)
            return false;

        ReminderSentAt = now;
        Raise(new MilestoneDueSoon(Id, ProjectId));
        return true;
    }

    // Managers only, on a writable project
    private static Error? Guard(BoardScope scope, Guid actorId) =>
        !scope.CanRead(actorId) ? TaskErrors.NotAllowed
        : !scope.CanManage(actorId) ? MilestoneErrors.NotAllowed
        : scope.IsReadOnly ? TaskErrors.BoardReadOnly
        : null;

    private void SetDetails(MilestoneDetails details)
    {
        Title = details.Title.Trim();
        Description = string.IsNullOrWhiteSpace(details.Description) ? null : details.Description.Trim();
        DueDate = details.DueDate;

        if (details.Deliverables is { } deliverables)
        {
            _deliverables.Clear();
            foreach (var (deliverable, index) in deliverables.Select((d, i) => (d, i)))
                _deliverables.Add(MilestoneDeliverable.Create(Id, deliverable.Title, deliverable.Url, index));
        }
    }
}

public sealed class MilestoneDeliverable : Entity
{
    private MilestoneDeliverable() { }

    public Guid MilestoneId { get; private set; }
    public string Title { get; private set; } = string.Empty;
    public string Url { get; private set; } = string.Empty;
    public int Position { get; private set; }

    internal static MilestoneDeliverable Create(Guid milestoneId, string title, string url, int position) =>
        new() { MilestoneId = milestoneId, Title = title.Trim(), Url = url.Trim(), Position = position };
}

/// <summary>
/// A comment on a milestone by a member or a supervisor (review comments are saved as comments too). The author or a
/// project manager deletes it.
/// </summary>
public sealed class MilestoneComment : Entity
{
    public const int ContentMaxLength = 2000;

    private MilestoneComment() { }

    public Guid MilestoneId { get; private set; }
    public Guid AuthorId { get; private set; }
    public string Content { get; private set; } = string.Empty;
    public DateTime CreatedAt { get; private set; }

    public static Result<MilestoneComment> Post(BoardScope scope, Milestone milestone, Guid authorId, string content, DateTime now)
    {
        if (!scope.CanRead(authorId))
            return TaskErrors.NotAllowed;

        if (scope.IsReadOnly)
            return TaskErrors.BoardReadOnly;

        return new MilestoneComment { MilestoneId = milestone.Id, AuthorId = authorId, Content = content.Trim(), CreatedAt = now };
    }

    public Result Delete(BoardScope scope, Guid actorId)
    {
        if (!scope.CanRead(actorId))
            return TaskErrors.NotAllowed;

        if (actorId != AuthorId && !scope.CanManage(actorId))
            return MilestoneErrors.CannotDeleteComment;

        return scope.IsReadOnly ? TaskErrors.BoardReadOnly : Result.Success();
    }
}

public static class MilestoneErrors
{
    public static readonly Error NotFound = Error.NotFound("Milestone.NotFound", "Milestone not found.");
    public static readonly Error NotAllowed = Error.Forbidden("Milestone.NotAllowed", "Only project managers can do this with milestones.");
    public static readonly Error CannotReview = Error.Forbidden("Milestone.CannotReview", "Only supervisors and project managers review milestones.");
    public static readonly Error CannotDeleteComment = Error.Forbidden("Milestone.CannotDeleteComment", "Only the author or a project manager can delete a comment.");
    public static readonly Error CommentNotFound = Error.NotFound("Milestone.CommentNotFound", "Comment not found.");
    public static readonly Error NotSubmitted = Error.Conflict("Milestone.NotSubmitted", "Only a submitted milestone can be reviewed.");
    public static readonly Error InvalidTransition = Error.Conflict("Milestone.InvalidTransition", "The milestone can't move to that status from its current one.");
    public static readonly Error CommentRequired = Error.Validation("Milestone.CommentRequired", "Say what needs to change.");
    public static readonly Error TooMany = Error.Conflict("Milestone.TooMany", $"A project can have at most {Milestone.MaxPerProject} milestones.");
    public static readonly Error NotInProject = Error.Validation("Milestone.NotInProject", "The milestone must belong to the task's project.");
}
