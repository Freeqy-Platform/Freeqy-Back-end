using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Domain.Common;
using Freeqy.Domain.Kanban;
using Freeqy.Domain.Projects;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Kanban;

// ---------- List ----------

/// <summary>The project's labels, by name. Any member.</summary>
public sealed record ListTaskLabelsQuery(Guid ProjectId) : IQuery<IReadOnlyList<TaskLabelResponse>>;

public sealed class ListTaskLabelsQueryHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : IQueryHandler<ListTaskLabelsQuery, IReadOnlyList<TaskLabelResponse>>
{
    public async ValueTask<Result<IReadOnlyList<TaskLabelResponse>>> Handle(ListTaskLabelsQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var board = await db.LoadBoardAsync(query.ProjectId, userId, cancellationToken);
        if (board is null)
            return ProjectErrors.NotFound;

        if (board.Guard(userId, ProjectErrors.NotFound) is { } denied)
            return denied;

        return await db.TaskLabels
            .Where(l => l.ProjectId == query.ProjectId)
            .OrderBy(l => l.Name)
            .Select(l => new TaskLabelResponse(l.Id, l.Name, l.Color))
            .ToListAsync(cancellationToken);
    }
}

// ---------- Create / update ----------

public interface ITaskLabelInput
{
    string Name { get; }
    string Color { get; }
}

internal abstract class TaskLabelInputValidator<T> : AbstractValidator<T> where T : ITaskLabelInput
{
    protected TaskLabelInputValidator()
    {
        RuleFor(x => x.Name).NotEmpty()
            .Must(n => n.Trim().Length <= TaskLabel.NameMaxLength)
            .WithMessage($"Name must be 1 to {TaskLabel.NameMaxLength} characters.");
        RuleFor(x => x.Color).Must(TaskLabel.IsColor).WithMessage("Color must be a hex color like #1E90FF.");
    }
}

/// <summary>Project managers add a label (unique name per project, up to 30).</summary>
public sealed record CreateTaskLabelCommand(Guid ProjectId, string Name, string Color) : ICommand<Guid>, ITaskLabelInput;

internal sealed class CreateTaskLabelCommandValidator : TaskLabelInputValidator<CreateTaskLabelCommand>;

public sealed class CreateTaskLabelCommandHandler(IApplicationDbContext db, ICurrentUser currentUser) : ICommandHandler<CreateTaskLabelCommand, Guid>
{
    public async ValueTask<Result<Guid>> Handle(CreateTaskLabelCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var board = await db.LoadBoardAsync(command.ProjectId, userId, cancellationToken);
        if (board is null)
            return ProjectErrors.NotFound;

        if (board.Guard(userId, ProjectErrors.NotFound) is { } denied)
            return denied;

        var created = TaskLabel.Create(board.Scope, userId, command.Name, command.Color);
        if (created.IsFailure)
            return created.Error;

        if (await db.TaskLabels.CountAsync(l => l.ProjectId == command.ProjectId, cancellationToken) >= TaskLabel.MaxPerProject)
            return TaskLabelErrors.TooMany;

        if (await db.LabelNameTakenAsync(command.ProjectId, created.Value.NormalizedName, null, cancellationToken))
            return TaskLabelErrors.DuplicateName;

        db.TaskLabels.Add(created.Value);
        await db.SaveChangesAsync(cancellationToken);
        return created.Value.Id;
    }
}

/// <summary>Project managers rename or recolor a label.</summary>
public sealed record UpdateTaskLabelCommand(Guid ProjectId, Guid LabelId, string Name, string Color) : ICommand, ITaskLabelInput;

internal sealed class UpdateTaskLabelCommandValidator : TaskLabelInputValidator<UpdateTaskLabelCommand>;

public sealed class UpdateTaskLabelCommandHandler(IApplicationDbContext db, ICurrentUser currentUser) : ICommandHandler<UpdateTaskLabelCommand>
{
    public async ValueTask<Result> Handle(UpdateTaskLabelCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        if (await db.LoadLabelAsync(command.ProjectId, command.LabelId, userId, cancellationToken) is not ({ } label, { } board))
            return TaskLabelErrors.NotFound;

        if (board.Guard(userId, TaskLabelErrors.NotFound) is { } denied)
            return denied;

        var updated = label.Update(board.Scope, userId, command.Name, command.Color);
        if (updated.IsFailure)
            return updated;

        if (await db.LabelNameTakenAsync(command.ProjectId, label.NormalizedName, label.Id, cancellationToken))
            return TaskLabelErrors.DuplicateName;

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

// ---------- Delete ----------

/// <summary>Project managers delete a label; it comes off every task.</summary>
public sealed record DeleteTaskLabelCommand(Guid ProjectId, Guid LabelId) : ICommand;

public sealed class DeleteTaskLabelCommandHandler(IApplicationDbContext db, ICurrentUser currentUser) : ICommandHandler<DeleteTaskLabelCommand>
{
    public async ValueTask<Result> Handle(DeleteTaskLabelCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        if (await db.LoadLabelAsync(command.ProjectId, command.LabelId, userId, cancellationToken) is not ({ } label, { } board))
            return TaskLabelErrors.NotFound;

        if (board.Guard(userId, TaskLabelErrors.NotFound) is { } denied)
            return denied;

        var deleted = label.Delete(board.Scope, userId);
        if (deleted.IsFailure)
            return deleted;

        // The links to tasks go with it (cascade)
        db.TaskLabels.Remove(label);
        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

internal static class TaskLabelQueries
{
    public static async Task<(TaskLabel Label, BoardHost Board)?> LoadLabelAsync(
        this IApplicationDbContext db, Guid projectId, Guid labelId, Guid userId, CancellationToken cancellationToken)
    {
        var label = await db.TaskLabels.FirstOrDefaultAsync(l => l.Id == labelId && l.ProjectId == projectId, cancellationToken);
        if (label is null)
            return null;

        var board = await db.LoadBoardAsync(projectId, userId, cancellationToken);
        return board is null ? null : (label, board);
    }

    public static Task<bool> LabelNameTakenAsync(
        this IApplicationDbContext db, Guid projectId, string normalizedName, Guid? exceptId, CancellationToken cancellationToken) =>
        db.TaskLabels.AnyAsync(l => l.ProjectId == projectId && l.NormalizedName == normalizedName && l.Id != exceptId, cancellationToken);
}
