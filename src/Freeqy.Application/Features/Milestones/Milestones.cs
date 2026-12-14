using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Application.Features.Kanban;
using Freeqy.Application.Features.Notifications;
using Freeqy.Application.Features.Projects;
using Freeqy.Domain.Common;
using Freeqy.Domain.Kanban;
using Freeqy.Domain.Milestones;
using Freeqy.Domain.Notifications;
using Freeqy.Domain.Projects;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Freeqy.Application.Features.Milestones;

public sealed record MilestoneDeliverableResponse(string Title, string Url);

/// <param name="TaskCount">Live tasks linked to the milestone.</param>
/// <param name="DoneTaskCount">Of those, the ones in the Done column.</param>
public sealed record MilestoneResponse(
    Guid Id,
    Guid ProjectId,
    string Title,
    string? Description,
    DateOnly? DueDate,
    MilestoneStatus Status,
    int Position,
    IReadOnlyList<MilestoneDeliverableResponse> Deliverables,
    int TaskCount,
    int DoneTaskCount,
    DateTime? SubmittedAt,
    DateTime? ReviewedAt,
    TaskUserResponse? ReviewedBy,
    DateTime CreatedAt);

public sealed record MilestoneCommentResponse(Guid Id, Guid MilestoneId, TaskUserResponse Author, string Content, DateTime CreatedAt, bool CanDelete);

// ---------- Queries ----------

/// <summary>The project's milestones, in order, with their task counts. Members and supervisors.</summary>
public sealed record ListMilestonesQuery(Guid ProjectId) : IQuery<IReadOnlyList<MilestoneResponse>>;

public sealed class ListMilestonesQueryHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : IQueryHandler<ListMilestonesQuery, IReadOnlyList<MilestoneResponse>>
{
    public async ValueTask<Result<IReadOnlyList<MilestoneResponse>>> Handle(ListMilestonesQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var board = await db.LoadBoardAsync(query.ProjectId, userId, cancellationToken);
        if (board is null)
            return ProjectErrors.NotFound;

        if (board.Guard(userId, ProjectErrors.NotFound) is { } denied)
            return denied;

        var milestones = await db.Milestones
            .Include(m => m.Deliverables)
            .Where(m => m.ProjectId == query.ProjectId)
            .OrderBy(m => m.Position)
            .ToListAsync(cancellationToken);

        return Result.Success(await db.ToResponsesAsync(milestones, cancellationToken));
    }
}

public sealed record GetMilestoneQuery(Guid MilestoneId) : IQuery<MilestoneResponse>;

public sealed class GetMilestoneQueryHandler(IApplicationDbContext db, ICurrentUser currentUser) : IQueryHandler<GetMilestoneQuery, MilestoneResponse>
{
    public async ValueTask<Result<MilestoneResponse>> Handle(GetMilestoneQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        if (await db.LoadMilestoneAsync(query.MilestoneId, userId, cancellationToken) is not ({ } milestone, { } board))
            return MilestoneErrors.NotFound;

        if (board.Guard(userId, MilestoneErrors.NotFound) is { } denied)
            return denied;

        return (await db.ToResponsesAsync([milestone], cancellationToken))[0];
    }
}

// ---------- Create / update / delete ----------

public interface IMilestoneInput
{
    string Title { get; }
    string? Description { get; }
    IReadOnlyList<MilestoneDeliverableInput>? Deliverables { get; }
}

internal abstract class MilestoneInputValidator<T> : AbstractValidator<T> where T : IMilestoneInput
{
    protected MilestoneInputValidator()
    {
        RuleFor(x => x.Title).NotEmpty()
            .Must(t => t.Trim().Length <= Milestone.TitleMaxLength)
            .WithMessage($"Title must be 1 to {Milestone.TitleMaxLength} characters.");
        RuleFor(x => x.Description).MaximumLength(Milestone.DescriptionMaxLength);
        RuleFor(x => x.Deliverables)
            .Must(d => d is null || d.Count <= Milestone.MaxDeliverables)
            .WithMessage($"A milestone can have at most {Milestone.MaxDeliverables} deliverables.");
        RuleForEach(x => x.Deliverables).ChildRules(d =>
        {
            d.RuleFor(x => x.Title).NotEmpty().MaximumLength(Milestone.DeliverableTitleMaxLength);
            d.RuleFor(x => x.Url).NotEmpty().MaximumLength(Milestone.DeliverableUrlMaxLength)
                .Must(u => Uri.TryCreate(u, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
                .WithMessage("Url must be an http or https link.");
        });
    }
}

/// <summary>Project managers add a milestone (up to 30 per project).</summary>
public sealed record CreateMilestoneCommand(
    Guid ProjectId, string Title, string? Description, DateOnly? DueDate, IReadOnlyList<MilestoneDeliverableInput>? Deliverables = null)
    : ICommand<Guid>, IMilestoneInput
{
    public MilestoneDetails ToDetails() => new(Title, Description, DueDate, Deliverables ?? []);
}

internal sealed class CreateMilestoneCommandValidator : MilestoneInputValidator<CreateMilestoneCommand>;

public sealed class CreateMilestoneCommandHandler(IApplicationDbContext db, ICurrentUser currentUser) : ICommandHandler<CreateMilestoneCommand, Guid>
{
    public async ValueTask<Result<Guid>> Handle(CreateMilestoneCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var board = await db.LoadBoardAsync(command.ProjectId, userId, cancellationToken);
        if (board is null)
            return ProjectErrors.NotFound;

        if (board.Guard(userId, ProjectErrors.NotFound) is { } denied)
            return denied;

        var positions = await db.Milestones.Where(m => m.ProjectId == command.ProjectId).Select(m => m.Position).ToListAsync(cancellationToken);
        var created = Milestone.Create(board.Scope, userId, command.ToDetails(), positions.Count == 0 ? -1 : positions.Max());
        if (created.IsFailure)
            return created.Error;

        if (positions.Count >= Milestone.MaxPerProject)
            return MilestoneErrors.TooMany;

        db.Milestones.Add(created.Value);
        await db.SaveChangesAsync(cancellationToken);
        return created.Value.Id;
    }
}

/// <summary>Project managers edit a milestone. Deliverables null keeps the current ones; an empty list clears them.</summary>
public sealed record UpdateMilestoneCommand(
    Guid MilestoneId, string Title, string? Description, DateOnly? DueDate, IReadOnlyList<MilestoneDeliverableInput>? Deliverables = null)
    : ICommand, IMilestoneInput;

internal sealed class UpdateMilestoneCommandValidator : MilestoneInputValidator<UpdateMilestoneCommand>;

public sealed class UpdateMilestoneCommandHandler(IApplicationDbContext db, ICurrentUser currentUser) : ICommandHandler<UpdateMilestoneCommand>
{
    public ValueTask<Result> Handle(UpdateMilestoneCommand command, CancellationToken cancellationToken) =>
        db.ChangeMilestoneAsync(command.MilestoneId, currentUser.Id!.Value, (milestone, scope, userId) =>
            milestone.Update(scope, userId, new MilestoneDetails(command.Title, command.Description, command.DueDate, command.Deliverables)),
            cancellationToken);
}

/// <summary>Project managers delete a milestone. Its tasks stay, unlinked; its comments go with it.</summary>
public sealed record DeleteMilestoneCommand(Guid MilestoneId) : ICommand;

public sealed class DeleteMilestoneCommandHandler(IApplicationDbContext db, ICurrentUser currentUser) : ICommandHandler<DeleteMilestoneCommand>
{
    public ValueTask<Result> Handle(DeleteMilestoneCommand command, CancellationToken cancellationToken) =>
        db.ChangeMilestoneAsync(command.MilestoneId, currentUser.Id!.Value, (milestone, scope, userId) =>
        {
            var deleted = milestone.Delete(scope, userId);
            if (deleted.IsSuccess)
                db.Milestones.Remove(milestone);
            return deleted;
        }, cancellationToken);
}

// ---------- Status ----------

public enum MilestoneAction
{
    Start = 1,
    Submit = 2,
    Reopen = 3
}

/// <summary>Project managers start, submit or reopen a milestone.</summary>
public sealed record ChangeMilestoneStatusCommand(Guid MilestoneId, MilestoneAction Action) : ICommand;

internal sealed class ChangeMilestoneStatusCommandValidator : AbstractValidator<ChangeMilestoneStatusCommand>
{
    public ChangeMilestoneStatusCommandValidator() => RuleFor(x => x.Action).IsInEnum();
}

public sealed class ChangeMilestoneStatusCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<ChangeMilestoneStatusCommand>
{
    public ValueTask<Result> Handle(ChangeMilestoneStatusCommand command, CancellationToken cancellationToken) =>
        db.ChangeMilestoneAsync(command.MilestoneId, currentUser.Id!.Value, (milestone, scope, userId) => command.Action switch
        {
            MilestoneAction.Start => milestone.Start(scope, userId),
            MilestoneAction.Submit => milestone.Submit(scope, userId, timeProvider.GetUtcNow().UtcDateTime),
            _ => milestone.Reopen(scope, userId)
        }, cancellationToken);
}

/// <summary>
/// A supervisor or a project manager approves a submitted milestone, or requests changes with a comment. The comment is
/// also posted on the milestone.
/// </summary>
public sealed record ReviewMilestoneCommand(Guid MilestoneId, bool Approve, string? Comment) : ICommand;

internal sealed class ReviewMilestoneCommandValidator : AbstractValidator<ReviewMilestoneCommand>
{
    public ReviewMilestoneCommandValidator() => RuleFor(x => x.Comment).MaximumLength(MilestoneComment.ContentMaxLength);
}

public sealed class ReviewMilestoneCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<ReviewMilestoneCommand>
{
    public ValueTask<Result> Handle(ReviewMilestoneCommand command, CancellationToken cancellationToken) =>
        db.ChangeMilestoneAsync(command.MilestoneId, currentUser.Id!.Value, (milestone, scope, userId) =>
        {
            var now = timeProvider.GetUtcNow().UtcDateTime;
            var reviewed = milestone.Review(scope, userId, command.Approve, command.Comment, now);
            if (reviewed.IsSuccess && !string.IsNullOrWhiteSpace(command.Comment))
                db.MilestoneComments.Add(MilestoneComment.Post(scope, milestone, userId, command.Comment, now).Value);
            return reviewed;
        }, cancellationToken);
}

// ---------- Comments ----------

public sealed record ListMilestoneCommentsQuery(Guid MilestoneId, int Page = 1, int PageSize = Paging.DefaultPageSize)
    : IQuery<PagedResponse<MilestoneCommentResponse>>;

internal sealed class ListMilestoneCommentsQueryValidator : AbstractValidator<ListMilestoneCommentsQuery>
{
    public ListMilestoneCommentsQueryValidator() => this.ValidPaging(x => x.Page, x => x.PageSize);
}

public sealed class ListMilestoneCommentsQueryHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : IQueryHandler<ListMilestoneCommentsQuery, PagedResponse<MilestoneCommentResponse>>
{
    public async ValueTask<Result<PagedResponse<MilestoneCommentResponse>>> Handle(ListMilestoneCommentsQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        if (await db.LoadMilestoneAsync(query.MilestoneId, userId, cancellationToken) is not ({ } milestone, { } board))
            return MilestoneErrors.NotFound;

        if (board.Guard(userId, MilestoneErrors.NotFound) is { } denied)
            return denied;

        var canManage = board.Scope.CanManage(userId);
        var page = await (
            from c in db.MilestoneComments
            where c.MilestoneId == milestone.Id
            join u in db.Users on c.AuthorId equals u.Id
            orderby c.CreatedAt, c.Id
            select new { c.Id, c.AuthorId, c.Content, c.CreatedAt, Author = new TaskUserResponse(u.Id, u.UserName!, u.FirstName, u.LastName, u.PhotoUrl) })
            .ToPagedAsync(query.Page, query.PageSize, cancellationToken);

        var items = page.Items
            .Select(c => new MilestoneCommentResponse(c.Id, milestone.Id, c.Author, c.Content, c.CreatedAt, CanDelete: c.AuthorId == userId || canManage))
            .ToList();

        return new PagedResponse<MilestoneCommentResponse>(items, page.Page, page.PageSize, page.TotalCount);
    }
}

/// <summary>Members and supervisors comment on a milestone.</summary>
public sealed record PostMilestoneCommentCommand(Guid MilestoneId, string Content) : ICommand<Guid>;

internal sealed class PostMilestoneCommentCommandValidator : AbstractValidator<PostMilestoneCommentCommand>
{
    public PostMilestoneCommentCommandValidator() =>
        RuleFor(x => x.Content).NotEmpty()
            .Must(c => c.Trim().Length <= MilestoneComment.ContentMaxLength)
            .WithMessage($"Content must be 1 to {MilestoneComment.ContentMaxLength} characters.");
}

public sealed class PostMilestoneCommentCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<PostMilestoneCommentCommand, Guid>
{
    public async ValueTask<Result<Guid>> Handle(PostMilestoneCommentCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        if (await db.LoadMilestoneAsync(command.MilestoneId, userId, cancellationToken) is not ({ } milestone, { } board))
            return MilestoneErrors.NotFound;

        if (board.Guard(userId, MilestoneErrors.NotFound) is { } denied)
            return denied;

        var posted = MilestoneComment.Post(board.Scope, milestone, userId, command.Content, timeProvider.GetUtcNow().UtcDateTime);
        if (posted.IsFailure)
            return posted.Error;

        db.MilestoneComments.Add(posted.Value);
        await db.SaveChangesAsync(cancellationToken);
        return posted.Value.Id;
    }
}

/// <summary>The author or a project manager deletes a comment.</summary>
public sealed record DeleteMilestoneCommentCommand(Guid MilestoneId, Guid CommentId) : ICommand;

public sealed class DeleteMilestoneCommentCommandHandler(IApplicationDbContext db, ICurrentUser currentUser) : ICommandHandler<DeleteMilestoneCommentCommand>
{
    public async ValueTask<Result> Handle(DeleteMilestoneCommentCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        if (await db.LoadMilestoneAsync(command.MilestoneId, userId, cancellationToken) is not ({ } milestone, { } board))
            return MilestoneErrors.NotFound;

        if (board.Guard(userId, MilestoneErrors.NotFound) is { } denied)
            return denied;

        var comment = await db.MilestoneComments.FirstOrDefaultAsync(c => c.Id == command.CommentId && c.MilestoneId == milestone.Id, cancellationToken);
        if (comment is null)
            return MilestoneErrors.CommentNotFound;

        var deleted = comment.Delete(board.Scope, userId);
        if (deleted.IsFailure)
            return deleted;

        db.MilestoneComments.Remove(comment);
        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

// ---------- Reminders ----------

/// <summary>
/// Sends the one-time "due soon" reminder of unapproved milestones due within <see cref="TaskOptions.ReminderHoursBefore"/>,
/// skipping Archived and Completed projects. Run by the task reminder job.
/// </summary>
public sealed record SendMilestoneRemindersCommand : ICommand<int>;

public sealed class SendMilestoneRemindersCommandHandler(IApplicationDbContext db, TimeProvider timeProvider, IOptions<TaskOptions> options)
    : ICommandHandler<SendMilestoneRemindersCommand, int>
{
    public async ValueTask<Result<int>> Handle(SendMilestoneRemindersCommand command, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var lead = TimeSpan.FromHours(Math.Max(1, options.Value.ReminderHoursBefore));
        var today = DateOnly.FromDateTime(now);
        var lastDay = DateOnly.FromDateTime(now + lead);

        var due = await db.Milestones
            .Where(m => m.Status != MilestoneStatus.Approved && m.ReminderSentAt == null && m.DueDate >= today && m.DueDate <= lastDay)
            .Where(m => db.Projects.Any(p => p.Id == m.ProjectId
                && p.Status != ProjectStatus.Archived && p.Status != ProjectStatus.Completed))
            .ToListAsync(cancellationToken);

        var sent = due.Count(m => m.SendReminderIfDue(now, lead));
        if (sent > 0)
            await db.SaveChangesAsync(cancellationToken);

        return sent;
    }
}

// ---------- Notifications ----------

/// <summary>Who hears about milestones: submitted → supervisors and managers; reviewed → managers and supervisors; due soon → managers.</summary>
public sealed class MilestoneNotificationsHandler(
    IApplicationDbContext db,
    NotificationDispatcher dispatcher,
    ILogger<MilestoneNotificationsHandler> logger)
    : Mediator.INotificationHandler<MilestoneSubmitted>,
      Mediator.INotificationHandler<MilestoneReviewed>,
      Mediator.INotificationHandler<MilestoneDueSoon>,
      Mediator.INotificationHandler<SupervisorJoined>
{
    public ValueTask Handle(MilestoneSubmitted e, CancellationToken cancellationToken) => Run(e.ProjectId, async (project, scope, ct) =>
    {
        var title = await TitleOf(e.MilestoneId, ct);
        await dispatcher.SendAsync([.. scope.Supervisors, .. scope.Managers], Content(
            NotificationType.MilestoneSubmitted, "Milestone submitted",
            $"{await NameOf(e.SubmittedById, ct)} submitted \"{title}\" in {project.Name} for review.", e.SubmittedById, e), ct);
    }, cancellationToken);

    public ValueTask Handle(MilestoneReviewed e, CancellationToken cancellationToken) => Run(e.ProjectId, async (project, scope, ct) =>
    {
        var title = await TitleOf(e.MilestoneId, ct);
        var verdict = e.Approved ? "approved" : "requested changes to";
        await dispatcher.SendAsync([.. scope.Managers, .. scope.Supervisors], Content(
            NotificationType.MilestoneReviewed, e.Approved ? "Milestone approved" : "Changes requested",
            $"{await NameOf(e.ReviewedById, ct)} {verdict} \"{title}\" in {project.Name}.", e.ReviewedById, e), ct);
    }, cancellationToken);

    public ValueTask Handle(MilestoneDueSoon e, CancellationToken cancellationToken) => Run(e.ProjectId, async (project, scope, ct) =>
    {
        var title = await TitleOf(e.MilestoneId, ct);
        await dispatcher.SendAsync(scope.Managers, Content(
            NotificationType.MilestoneDueSoon, "Milestone due soon", $"\"{title}\" in {project.Name} is due soon.", null, e), ct);
    }, cancellationToken);

    public ValueTask Handle(SupervisorJoined e, CancellationToken cancellationToken) => Run(e.ProjectId, async (project, scope, ct) =>
        await dispatcher.SendAsync(scope.Managers, new NotificationContent(
            NotificationType.SupervisorJoined, "New supervisor",
            $"{await NameOf(e.UserId, ct)} is now supervising {project.Name}.", ActorId: e.UserId, ProjectId: e.ProjectId), ct),
        cancellationToken);

    private static NotificationContent Content(NotificationType type, string title, string body, Guid? actorId, object e) =>
        new(type, title, body, ActorId: actorId, ProjectId: e switch
        {
            MilestoneSubmitted s => s.ProjectId,
            MilestoneReviewed r => r.ProjectId,
            MilestoneDueSoon d => d.ProjectId,
            _ => null
        }, MilestoneId: e switch
        {
            MilestoneSubmitted s => s.MilestoneId,
            MilestoneReviewed r => r.MilestoneId,
            MilestoneDueSoon d => d.MilestoneId,
            _ => null
        });

    private async Task<string> TitleOf(Guid milestoneId, CancellationToken ct) =>
        await db.Milestones.Where(m => m.Id == milestoneId).Select(m => m.Title).FirstOrDefaultAsync(ct) ?? "A milestone";

    private async Task<string> NameOf(Guid userId, CancellationToken ct) =>
        (await db.Users.Where(u => u.Id == userId).Select(u => u.FirstName + " " + u.LastName).FirstOrDefaultAsync(ct))?.Trim() ?? "Someone";

    private async ValueTask Run(Guid projectId, Func<Project, BoardScope, CancellationToken, Task> send, CancellationToken ct)
    {
        try
        {
            var access = await db.LoadProjectAsync(projectId, Guid.Empty, ct);
            if (access is null)
                return;

            await send(access.Project, BoardScope.ForProject(access.Project, access.Team), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Sending milestone notifications for project {ProjectId} failed", projectId);
        }
    }
}

internal static class MilestoneQueries
{
    /// <summary>A milestone of a live project, plus the project's board. Null (not found) when either is missing.</summary>
    public static async Task<(Milestone Milestone, BoardHost Board)?> LoadMilestoneAsync(
        this IApplicationDbContext db, Guid milestoneId, Guid userId, CancellationToken cancellationToken)
    {
        var milestone = await db.Milestones.Include(m => m.Deliverables).FirstOrDefaultAsync(m => m.Id == milestoneId, cancellationToken);
        if (milestone is null)
            return null;

        var board = await db.LoadBoardAsync(milestone.ProjectId, userId, cancellationToken);
        return board is null ? null : (milestone, board);
    }

    /// <summary>Loads the milestone and its board, hides private projects from outsiders, applies the change and saves it.</summary>
    public static async ValueTask<Result> ChangeMilestoneAsync(
        this IApplicationDbContext db,
        Guid milestoneId,
        Guid userId,
        Func<Milestone, BoardScope, Guid, Result> change,
        CancellationToken cancellationToken)
    {
        if (await db.LoadMilestoneAsync(milestoneId, userId, cancellationToken) is not ({ } milestone, { } board))
            return MilestoneErrors.NotFound;

        if (board.Guard(userId, MilestoneErrors.NotFound) is { } denied)
            return denied;

        var changed = change(milestone, board.Scope, userId);
        if (changed.IsFailure)
            return changed;

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }

    public static async Task<IReadOnlyList<MilestoneResponse>> ToResponsesAsync(
        this IApplicationDbContext db, IReadOnlyList<Milestone> milestones, CancellationToken cancellationToken)
    {
        var ids = milestones.Select(m => m.Id).ToList();
        var counts = await db.TaskItems
            .Where(t => t.MilestoneId != null && ids.Contains(t.MilestoneId.Value))
            .GroupBy(t => t.MilestoneId!.Value)
            .Select(g => new { Id = g.Key, Total = g.Count(), Done = g.Count(t => t.Status == TaskItemStatus.Done) })
            .ToDictionaryAsync(x => x.Id, cancellationToken);

        var reviewerIds = milestones.Where(m => m.ReviewedById != null).Select(m => m.ReviewedById!.Value).Distinct().ToList();
        var reviewers = await db.Users
            .Where(u => reviewerIds.Contains(u.Id))
            .Select(u => new TaskUserResponse(u.Id, u.UserName!, u.FirstName, u.LastName, u.PhotoUrl))
            .ToDictionaryAsync(u => u.UserId, cancellationToken);

        return milestones
            .Select(m => new MilestoneResponse(
                m.Id, m.ProjectId, m.Title, m.Description, m.DueDate, m.Status, m.Position,
                m.Deliverables.OrderBy(d => d.Position).Select(d => new MilestoneDeliverableResponse(d.Title, d.Url)).ToList(),
                counts.TryGetValue(m.Id, out var c) ? c.Total : 0,
                counts.TryGetValue(m.Id, out var c2) ? c2.Done : 0,
                m.SubmittedAt is { } s ? DateTime.SpecifyKind(s, DateTimeKind.Utc) : null,
                m.ReviewedAt is { } r ? DateTime.SpecifyKind(r, DateTimeKind.Utc) : null,
                m.ReviewedById is { } reviewer && reviewers.TryGetValue(reviewer, out var who) ? who : null,
                DateTime.SpecifyKind(m.CreatedAt, DateTimeKind.Utc)))
            .ToList();
    }
}
