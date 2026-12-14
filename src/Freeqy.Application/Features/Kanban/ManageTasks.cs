using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Domain.Common;
using Freeqy.Domain.Kanban;
using Freeqy.Domain.Milestones;
using Freeqy.Domain.Projects;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Freeqy.Application.Features.Kanban;

// ---------- Create ----------

/// <summary>
/// Any project member adds a task at the end of <paramref name="Status"/> (default Todo). Assignees must be project
/// members and labels must belong to the project.
/// </summary>
public sealed record CreateTaskCommand(
    Guid ProjectId,
    string Title,
    string? Description,
    TaskPriority Priority,
    DateTimeOffset? DueDate,
    TaskItemStatus? Status,
    IReadOnlyCollection<Guid>? AssigneeIds,
    IReadOnlyCollection<Guid>? LabelIds) : ICommand<Guid>, ITaskInput;

internal sealed class CreateTaskCommandValidator : AbstractValidator<CreateTaskCommand>
{
    public CreateTaskCommandValidator()
    {
        this.ValidTaskInput();
        RuleFor(x => x.Status).IsInEnum();
        RuleFor(x => x.AssigneeIds).ValidIds(TaskItem.MaxAssignees, "assignees");
        RuleFor(x => x.LabelIds).ValidIds(TaskItem.MaxLabels, "labels");
    }
}

public sealed class CreateTaskCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<CreateTaskCommand, Guid>
{
    public async ValueTask<Result<Guid>> Handle(CreateTaskCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var board = await db.LoadBoardAsync(command.ProjectId, userId, cancellationToken);
        if (board is null)
            return ProjectErrors.NotFound;

        if (board.Guard(userId, ProjectErrors.NotFound) is { } denied)
            return denied;

        var status = command.Status ?? TaskItemStatus.Todo;
        if (status != TaskItemStatus.Done && !board.Scope.IsReadOnly
            && await db.OpenTaskCountAsync(command.ProjectId, cancellationToken) >= TaskItem.MaxOpenTasks)
            return TaskErrors.TooManyOpenTasks;

        var lastPosition = await db.TaskItems
            .Where(t => t.ProjectId == command.ProjectId && t.Status == status)
            .MaxAsync(t => (int?)t.Position, cancellationToken) ?? -1;

        var created = TaskItem.Create(
            board.Scope, userId, command.ToDetails(), status, command.AssigneeIds, command.LabelIds,
            await db.LabelIdsAsync(command.ProjectId, cancellationToken), lastPosition, timeProvider.GetUtcNow().UtcDateTime);
        if (created.IsFailure)
            return created.Error;

        db.TaskItems.Add(created.Value);
        await db.SaveChangesAsync(cancellationToken);
        return created.Value.Id;
    }
}

// ---------- Update ----------

/// <summary>Any project member replaces the details. Changing the due date re-arms its reminder.</summary>
public sealed record UpdateTaskCommand(Guid TaskId, string Title, string? Description, TaskPriority Priority, DateTimeOffset? DueDate)
    : ICommand, ITaskInput;

internal sealed class UpdateTaskCommandValidator : AbstractValidator<UpdateTaskCommand>
{
    public UpdateTaskCommandValidator() => this.ValidTaskInput();
}

public sealed class UpdateTaskCommandHandler(IApplicationDbContext db, ICurrentUser currentUser) : ICommandHandler<UpdateTaskCommand>
{
    public ValueTask<Result> Handle(UpdateTaskCommand command, CancellationToken cancellationToken) =>
        db.ChangeTaskAsync(command.TaskId, currentUser.Id!.Value, (task, scope, userId) =>
            Task.FromResult(task.Update(scope, userId, command.ToDetails())), cancellationToken);
}

// ---------- Assignees and labels ----------

/// <summary>Replaces the assignees (project members, up to 5). Users added are notified.</summary>
public sealed record SetTaskAssigneesCommand(Guid TaskId, IReadOnlyCollection<Guid> UserIds) : ICommand;

internal sealed class SetTaskAssigneesCommandValidator : AbstractValidator<SetTaskAssigneesCommand>
{
    public SetTaskAssigneesCommandValidator() =>
        RuleFor(x => x.UserIds).NotNull().ValidIds(TaskItem.MaxAssignees, "assignees");
}

public sealed class SetTaskAssigneesCommandHandler(IApplicationDbContext db, ICurrentUser currentUser) : ICommandHandler<SetTaskAssigneesCommand>
{
    public ValueTask<Result> Handle(SetTaskAssigneesCommand command, CancellationToken cancellationToken) =>
        db.ChangeTaskAsync(command.TaskId, currentUser.Id!.Value, (task, scope, userId) =>
            Task.FromResult(task.Assign(scope, userId, command.UserIds)), cancellationToken);
}

/// <summary>Replaces the labels (the project's own, up to 10).</summary>
public sealed record SetTaskLabelsCommand(Guid TaskId, IReadOnlyCollection<Guid> LabelIds) : ICommand;

internal sealed class SetTaskLabelsCommandValidator : AbstractValidator<SetTaskLabelsCommand>
{
    public SetTaskLabelsCommandValidator() =>
        RuleFor(x => x.LabelIds).NotNull().ValidIds(TaskItem.MaxLabels, "labels");
}

public sealed class SetTaskLabelsCommandHandler(IApplicationDbContext db, ICurrentUser currentUser) : ICommandHandler<SetTaskLabelsCommand>
{
    public ValueTask<Result> Handle(SetTaskLabelsCommand command, CancellationToken cancellationToken) =>
        db.ChangeTaskAsync(command.TaskId, currentUser.Id!.Value, async (task, scope, userId) =>
            task.SetLabels(scope, userId, command.LabelIds, await db.LabelIdsAsync(task.ProjectId, cancellationToken)), cancellationToken);
}

// ---------- Milestone ----------

/// <summary>Any project member links the task to one of the project's milestones, or unlinks it with null.</summary>
public sealed record SetTaskMilestoneCommand(Guid TaskId, Guid? MilestoneId) : ICommand;

public sealed class SetTaskMilestoneCommandHandler(IApplicationDbContext db, ICurrentUser currentUser) : ICommandHandler<SetTaskMilestoneCommand>
{
    public ValueTask<Result> Handle(SetTaskMilestoneCommand command, CancellationToken cancellationToken) =>
        db.ChangeTaskAsync(command.TaskId, currentUser.Id!.Value, async (task, scope, userId) =>
        {
            if (command.MilestoneId is { } milestoneId
                && !await db.Milestones.AnyAsync(m => m.Id == milestoneId && m.ProjectId == task.ProjectId, cancellationToken))
                return MilestoneErrors.NotInProject;

            return task.LinkMilestone(scope, userId, command.MilestoneId);
        }, cancellationToken);
}

// ---------- Move ----------

/// <summary>
/// Any project member moves a task to 0-based <paramref name="Position"/> of <paramref name="Status"/> (past the end
/// means last). The cards of the columns involved are renumbered.
/// </summary>
public sealed record MoveTaskCommand(Guid TaskId, TaskItemStatus Status, int Position) : ICommand;

internal sealed class MoveTaskCommandValidator : AbstractValidator<MoveTaskCommand>
{
    public MoveTaskCommandValidator()
    {
        RuleFor(x => x.Status).IsInEnum();
        RuleFor(x => x.Position).GreaterThanOrEqualTo(0);
    }
}

public sealed class MoveTaskCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<MoveTaskCommand>
{
    public ValueTask<Result> Handle(MoveTaskCommand command, CancellationToken cancellationToken) =>
        db.ChangeTaskAsync(command.TaskId, currentUser.Id!.Value, async (task, scope, userId) =>
        {
            if (scope.CanChange(userId) is { } denied)
                return denied;

            // Reopening a Done task counts against the open-task limit
            if (!task.IsOpen && command.Status != TaskItemStatus.Done
                && await db.OpenTaskCountAsync(task.ProjectId, cancellationToken) >= TaskItem.MaxOpenTasks)
                return TaskErrors.TooManyOpenTasks;

            var statuses = new[] { task.Status, command.Status };
            var board = await db.TaskItems
                .Where(t => t.ProjectId == task.ProjectId && statuses.Contains(t.Status))
                .ToListAsync(cancellationToken);

            return task.Move(scope, userId, command.Status, command.Position, board, timeProvider.GetUtcNow().UtcDateTime);
        }, cancellationToken);
}

// ---------- Delete ----------

/// <summary>The creator (while a member) or a project manager deletes a task. It is soft-deleted.</summary>
public sealed record DeleteTaskCommand(Guid TaskId) : ICommand;

public sealed class DeleteTaskCommandHandler(IApplicationDbContext db, ICurrentUser currentUser) : ICommandHandler<DeleteTaskCommand>
{
    public async ValueTask<Result> Handle(DeleteTaskCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;

        // Children aren't loaded, so EF doesn't delete them with the task (which itself is only marked deleted)
        if (await db.LoadTaskAsync(command.TaskId, userId, cancellationToken, withChildren: false) is not ({ } task, { } board))
            return TaskErrors.NotFound;

        if (board.Guard(userId, TaskErrors.NotFound) is { } hidden)
            return hidden;

        var deleted = task.Delete(board.Scope, userId);
        if (deleted.IsFailure)
            return deleted.Error;

        db.TaskItems.Remove(task);
        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

// ---------- Checklist ----------

public sealed record AddChecklistItemCommand(Guid TaskId, string Text) : ICommand<Guid>;

internal sealed class AddChecklistItemCommandValidator : AbstractValidator<AddChecklistItemCommand>
{
    public AddChecklistItemCommandValidator() => RuleFor(x => x.Text).ValidChecklistText();
}

public sealed class AddChecklistItemCommandHandler(IApplicationDbContext db, ICurrentUser currentUser) : ICommandHandler<AddChecklistItemCommand, Guid>
{
    public async ValueTask<Result<Guid>> Handle(AddChecklistItemCommand command, CancellationToken cancellationToken)
    {
        var itemId = Guid.Empty;
        var result = await db.ChangeTaskAsync(command.TaskId, currentUser.Id!.Value, (task, scope, userId) =>
        {
            var added = task.AddChecklistItem(scope, userId, command.Text);
            if (added.IsFailure)
                return Task.FromResult(Result.Failure(added.Error));

            itemId = added.Value.Id;
            return Task.FromResult(Result.Success());
        }, cancellationToken);

        return result.IsFailure ? result.Error : itemId;
    }
}

public sealed record UpdateChecklistItemCommand(Guid TaskId, Guid ItemId, string Text, bool IsDone) : ICommand;

internal sealed class UpdateChecklistItemCommandValidator : AbstractValidator<UpdateChecklistItemCommand>
{
    public UpdateChecklistItemCommandValidator() => RuleFor(x => x.Text).ValidChecklistText();
}

public sealed class UpdateChecklistItemCommandHandler(IApplicationDbContext db, ICurrentUser currentUser) : ICommandHandler<UpdateChecklistItemCommand>
{
    public ValueTask<Result> Handle(UpdateChecklistItemCommand command, CancellationToken cancellationToken) =>
        db.ChangeTaskAsync(command.TaskId, currentUser.Id!.Value, (task, scope, userId) =>
            Task.FromResult(task.UpdateChecklistItem(scope, userId, command.ItemId, command.Text, command.IsDone)), cancellationToken);
}

public sealed record RemoveChecklistItemCommand(Guid TaskId, Guid ItemId) : ICommand;

public sealed class RemoveChecklistItemCommandHandler(IApplicationDbContext db, ICurrentUser currentUser) : ICommandHandler<RemoveChecklistItemCommand>
{
    public ValueTask<Result> Handle(RemoveChecklistItemCommand command, CancellationToken cancellationToken) =>
        db.ChangeTaskAsync(command.TaskId, currentUser.Id!.Value, (task, scope, userId) =>
            Task.FromResult(task.RemoveChecklistItem(scope, userId, command.ItemId)), cancellationToken);
}

// ---------- Due-date reminders ----------

/// <summary>
/// Marks open tasks due within <see cref="TaskOptions.ReminderHoursBefore"/> as reminded; the raised
/// <see cref="TaskDueSoon"/> events send the notifications. Tasks of deleted, Archived or Completed projects are skipped.
/// Run by the reminder job. Returns how many tasks.
/// </summary>
public sealed record SendTaskRemindersCommand : ICommand<int>;

public sealed class SendTaskRemindersCommandHandler(IApplicationDbContext db, TimeProvider timeProvider, IOptions<TaskOptions> options)
    : ICommandHandler<SendTaskRemindersCommand, int>
{
    public async ValueTask<Result<int>> Handle(SendTaskRemindersCommand command, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var lead = TimeSpan.FromHours(Math.Max(1, options.Value.ReminderHoursBefore));
        var until = now + lead;

        var due = await db.TaskItems
            .Include(t => t.Assignees)
            .Where(t => t.Status != TaskItemStatus.Done && t.ReminderSentAt == null && t.DueDate > now && t.DueDate <= until)
            .Where(t => db.Projects.Any(p => p.Id == t.ProjectId
                && p.Status != ProjectStatus.Archived && p.Status != ProjectStatus.Completed))
            .ToListAsync(cancellationToken);

        var sent = due.Count(t => t.SendReminderIfDue(now, lead));
        if (sent > 0)
            await db.SaveChangesAsync(cancellationToken);

        return sent;
    }
}

internal static class TaskChanges
{
    public static IRuleBuilderOptions<T, string> ValidChecklistText<T>(this IRuleBuilder<T, string> rule) =>
        rule.NotEmpty()
            .Must(t => t.Trim().Length <= TaskChecklistItem.TextMaxLength)
            .WithMessage($"Text must be 1 to {TaskChecklistItem.TextMaxLength} characters.");

    /// <summary>Loads the task and its board, hides private projects from outsiders, applies the change and saves it.</summary>
    public static async ValueTask<Result> ChangeTaskAsync(
        this IApplicationDbContext db,
        Guid taskId,
        Guid userId,
        Func<TaskItem, BoardScope, Guid, Task<Result>> change,
        CancellationToken cancellationToken)
    {
        if (await db.LoadTaskAsync(taskId, userId, cancellationToken) is not ({ } task, { } board))
            return TaskErrors.NotFound;

        if (board.Guard(userId, TaskErrors.NotFound) is { } denied)
            return denied;

        var changed = await change(task, board.Scope, userId);
        if (changed.IsFailure)
            return changed;

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}
