using Freeqy.Domain.Common;

namespace Freeqy.Domain.Moderation;

public enum ReportTargetType
{
    User = 1,
    Project = 2,
    Team = 3,
    Message = 4,
    Endorsement = 5,
    Showcase = 6
}

public enum ReportReason
{
    Spam = 1,
    Harassment = 2,
    Inappropriate = 3,
    Impersonation = 4,
    Scam = 5,

    /// <summary>Needs <see cref="Report.Details"/>.</summary>
    Other = 6
}

public enum ReportStatus
{
    Open = 1,

    /// <summary>An admin picked it up.</summary>
    InReview = 2,

    Resolved = 3,
    Dismissed = 4
}

/// <summary>What the admin did when resolving a report.</summary>
public enum ReportAction
{
    None = 1,

    /// <summary>
    /// A message or an endorsement is deleted, a showcase is unpublished, a project or a team is suspended. A user target
    /// has no content to remove (use <see cref="BlockUser"/>).
    /// </summary>
    RemoveContent = 2,

    /// <summary>The target's owner (the reported user, the message's sender...) gets their account blocked.</summary>
    BlockUser = 3
}

/// <summary>A report was resolved or dismissed. To the reporter.</summary>
public sealed record ReportClosed(
    Guid ReportId, Guid ReporterId, ReportTargetType TargetType, Guid TargetId, ReportStatus Status, ReportAction? Action, Guid ClosedById) : IDomainEvent;

/// <summary>
/// An admin removed reported content. Raised once per decision (on the report the admin acted on), for the content's
/// owner. <paramref name="Reason"/> is the reason of that report.
/// </summary>
public sealed record ReportedContentRemoved(
    Guid ReportId, ReportTargetType TargetType, Guid TargetId, Guid OwnerId, ReportReason Reason, Guid RemovedById) : IDomainEvent;

public static class ReportErrors
{
    public static readonly Error NotFound = Error.NotFound("Report.NotFound", "Report not found.");
    public static readonly Error TargetNotFound = Error.NotFound("Report.TargetNotFound", "The reported item doesn't exist or you can't see it.");
    public static readonly Error CannotReportSelf = Error.Validation("Report.CannotReportSelf", "You can't report yourself or your own content.");
    public static readonly Error AlreadyReported = Error.Conflict("Report.AlreadyReported", "You already have an open report on this item.");
    public static readonly Error DetailsRequired = Error.Validation("Report.DetailsRequired", "Describe the problem when the reason is Other.");
    public static readonly Error AlreadyClosed = Error.Conflict("Report.AlreadyClosed", "This report was already resolved or dismissed.");
    public static readonly Error ActionNotSupported = Error.Validation("Report.ActionNotSupported", "This action doesn't apply to this kind of report.");
}

/// <summary>
/// A user flags something for the admins. Rules:
/// <list type="bullet">
/// <item>One open (Open or InReview) report per reporter and target; handlers check it.</item>
/// <item><see cref="Snapshot"/> keeps what the item said when it was reported, so admins see it even after edits.</item>
/// <item>Open → InReview → Resolved (with an action) or Dismissed. Closing is final.</item>
/// </list>
/// </summary>
public sealed class Report : Entity
{
    public const int DetailsMaxLength = 1000;
    public const int SnapshotMaxLength = 2000;
    public const int NoteMaxLength = 1000;

    private Report() { }

    public Guid ReporterId { get; private set; }
    public ReportTargetType TargetType { get; private set; }
    public Guid TargetId { get; private set; }

    /// <summary>The user behind the target: the reported user, the sender, the writer, the project's or team's owner.</summary>
    public Guid? TargetOwnerId { get; private set; }

    public ReportReason Reason { get; private set; }
    public string? Details { get; private set; }

    /// <summary>The target's text when it was reported (name and description, message text, endorsement text...).</summary>
    public string? Snapshot { get; private set; }

    public ReportStatus Status { get; private set; }
    public DateTime CreatedAt { get; private set; }

    public Guid? ReviewerId { get; private set; }
    public DateTime? ReviewStartedAt { get; private set; }

    public ReportAction? Action { get; private set; }
    public string? AdminNote { get; private set; }
    public Guid? ClosedById { get; private set; }
    public DateTime? ClosedAt { get; private set; }

    public bool IsOpen => Status is ReportStatus.Open or ReportStatus.InReview;

    public static Result<Report> Create(
        Guid reporterId,
        ReportTargetType targetType,
        Guid targetId,
        Guid? targetOwnerId,
        ReportReason reason,
        string? details,
        string? snapshot,
        DateTime now)
    {
        if (targetOwnerId == reporterId)
            return ReportErrors.CannotReportSelf;

        details = Clean(details);
        if (reason == ReportReason.Other && details is null)
            return ReportErrors.DetailsRequired;

        return new Report
        {
            ReporterId = reporterId,
            TargetType = targetType,
            TargetId = targetId,
            TargetOwnerId = targetOwnerId,
            Reason = reason,
            Details = Truncate(details, DetailsMaxLength),
            Snapshot = Truncate(Clean(snapshot), SnapshotMaxLength),
            Status = ReportStatus.Open,
            CreatedAt = now
        };
    }

    /// <summary>An admin takes it. Taking an InReview report again moves it to the new reviewer.</summary>
    public Result StartReview(Guid adminId, DateTime now)
    {
        if (!IsOpen)
            return ReportErrors.AlreadyClosed;

        Status = ReportStatus.InReview;
        ReviewerId = adminId;
        ReviewStartedAt = now;
        return Result.Success();
    }

    /// <summary>
    /// Closes the report as resolved. <paramref name="primary"/>: the report the admin acted on (the others on the same
    /// target are closed with it); only that one raises <see cref="ReportedContentRemoved"/>.
    /// </summary>
    public Result Resolve(Guid adminId, ReportAction action, string? note, DateTime now, bool primary = true)
    {
        if (!IsOpen)
            return ReportErrors.AlreadyClosed;

        if (action == ReportAction.RemoveContent && TargetType == ReportTargetType.User)
            return ReportErrors.ActionNotSupported;

        Close(ReportStatus.Resolved, action, adminId, note, now);

        if (primary && action == ReportAction.RemoveContent && TargetOwnerId is { } ownerId)
            Raise(new ReportedContentRemoved(Id, TargetType, TargetId, ownerId, Reason, adminId));

        return Result.Success();
    }

    public Result Dismiss(Guid adminId, string? note, DateTime now)
    {
        if (!IsOpen)
            return ReportErrors.AlreadyClosed;

        Close(ReportStatus.Dismissed, null, adminId, note, now);
        return Result.Success();
    }

    private void Close(ReportStatus status, ReportAction? action, Guid adminId, string? note, DateTime now)
    {
        Status = status;
        Action = action;
        AdminNote = Truncate(Clean(note), NoteMaxLength);
        ClosedById = adminId;
        ClosedAt = now;
        Raise(new ReportClosed(Id, ReporterId, TargetType, TargetId, status, action, adminId));
    }

    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static string? Truncate(string? text, int max) =>
        text is null || text.Length <= max ? text : string.Concat(text.AsSpan(0, max - 1), "…");
}
