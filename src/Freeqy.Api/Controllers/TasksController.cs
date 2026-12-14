using Freeqy.Api.Infrastructure;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Kanban;
using Freeqy.Domain.Common;
using Freeqy.Domain.Kanban;
using Mediator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Freeqy.Api.Controllers;

/// <summary>
/// A project's Kanban board: tasks in the columns Todo, InProgress, Review and Done, with assignees, labels, a
/// checklist and comments. Every project member creates, edits and moves tasks; the creator or a manager (Owner/Lead)
/// deletes them; managers manage labels. Archived and Completed projects are read-only (409). Outsiders get 403 for
/// public projects and 404 for private ones. Realtime events come from the SignalR hub at /hubs/board.
/// </summary>
[Route("api/v1")]
[Authorize]
public sealed class TasksController(ISender sender) : ApiController
{
    // ---------- Board and lists ----------

    /// <summary>The labels and the four columns in board order (Done: first 100 cards). Optional assignee/label filters.</summary>
    [HttpGet("projects/{projectId:guid}/board")]
    [ProducesResponseType<BoardResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Board(Guid projectId, [FromQuery] Guid? assigneeId, [FromQuery] Guid? labelId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new GetBoardQuery(projectId, assigneeId, labelId), cancellationToken), Ok);

    /// <summary>The project's tasks, paged, by column then board order. search matches the title; milestoneId filters by milestone.</summary>
    [HttpGet("projects/{projectId:guid}/tasks")]
    [ProducesResponseType<PagedResponse<TaskCardResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List(Guid projectId, [FromQuery] ListRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new ListTasksQuery(
            projectId, request.Status, request.AssigneeId, request.LabelId, request.Search, request.Page, request.PageSize, request.MilestoneId),
            cancellationToken), Ok);

    /// <summary>Tasks assigned to the caller, soonest due first. Done ones only with includeDone.</summary>
    [HttpGet("tasks/mine")]
    [ProducesResponseType<PagedResponse<TaskCardResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Mine(
        [FromQuery] bool includeDone = false, [FromQuery] int page = 1, [FromQuery] int pageSize = Paging.DefaultPageSize,
        CancellationToken cancellationToken = default) =>
        Match(await sender.Send(new ListMyTasksQuery(includeDone, page, pageSize), cancellationToken), Ok);

    // ---------- Tasks ----------

    /// <summary>Adds a task at the end of status (default Todo). dueDate takes an offset and is stored in UTC.</summary>
    [HttpPost("projects/{projectId:guid}/tasks")]
    [ProducesResponseType<CreatedResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> Create(Guid projectId, CreateRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new CreateTaskCommand(
                projectId, request.Title, request.Description, request.Priority ?? TaskPriority.Medium, request.DueDate,
                request.Status, request.AssigneeIds, request.LabelIds), cancellationToken),
            id => CreatedAtAction(nameof(Get), new { taskId = id }, new CreatedResponse(id)));

    [HttpGet("tasks/{taskId:guid}")]
    [ProducesResponseType<TaskDetailsResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(Guid taskId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new GetTaskQuery(taskId), cancellationToken), Ok);

    /// <summary>Replaces title, description, priority and due date.</summary>
    [HttpPut("tasks/{taskId:guid}")]
    public async Task<IActionResult> Update(Guid taskId, UpdateRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new UpdateTaskCommand(taskId, request.Title, request.Description, request.Priority, request.DueDate),
            cancellationToken), NoContent);

    /// <summary>Moves the task to 0-based position of status (past the end means last).</summary>
    [HttpPost("tasks/{taskId:guid}/move")]
    public async Task<IActionResult> Move(Guid taskId, MoveRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new MoveTaskCommand(taskId, request.Status, request.Position), cancellationToken), NoContent);

    /// <summary>Replaces the assignees (project members, up to 5).</summary>
    [HttpPut("tasks/{taskId:guid}/assignees")]
    public async Task<IActionResult> Assign(Guid taskId, AssigneesRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new SetTaskAssigneesCommand(taskId, request.UserIds), cancellationToken), NoContent);

    /// <summary>Replaces the labels (the project's own, up to 10).</summary>
    [HttpPut("tasks/{taskId:guid}/labels")]
    public async Task<IActionResult> SetLabels(Guid taskId, LabelIdsRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new SetTaskLabelsCommand(taskId, request.LabelIds), cancellationToken), NoContent);

    /// <summary>Links the task to a milestone of its project; milestoneId null unlinks it.</summary>
    [HttpPut("tasks/{taskId:guid}/milestone")]
    public async Task<IActionResult> SetMilestone(Guid taskId, MilestoneLinkRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new SetTaskMilestoneCommand(taskId, request.MilestoneId), cancellationToken), NoContent);

    [HttpDelete("tasks/{taskId:guid}")]
    public async Task<IActionResult> Delete(Guid taskId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new DeleteTaskCommand(taskId), cancellationToken), NoContent);

    // ---------- Checklist ----------

    [HttpPost("tasks/{taskId:guid}/checklist")]
    [ProducesResponseType<CreatedResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> AddChecklistItem(Guid taskId, ChecklistItemRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new AddChecklistItemCommand(taskId, request.Text), cancellationToken),
            id => CreatedAtAction(nameof(Get), new { taskId }, new CreatedResponse(id)));

    [HttpPut("tasks/{taskId:guid}/checklist/{itemId:guid}")]
    public async Task<IActionResult> UpdateChecklistItem(Guid taskId, Guid itemId, ChecklistItemRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new UpdateChecklistItemCommand(taskId, itemId, request.Text, request.IsDone), cancellationToken), NoContent);

    [HttpDelete("tasks/{taskId:guid}/checklist/{itemId:guid}")]
    public async Task<IActionResult> RemoveChecklistItem(Guid taskId, Guid itemId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new RemoveChecklistItemCommand(taskId, itemId), cancellationToken), NoContent);

    // ---------- Comments ----------

    /// <summary>Oldest first.</summary>
    [HttpGet("tasks/{taskId:guid}/comments")]
    [ProducesResponseType<PagedResponse<TaskCommentResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Comments(
        Guid taskId, [FromQuery] int page = 1, [FromQuery] int pageSize = Paging.DefaultPageSize, CancellationToken cancellationToken = default) =>
        Match(await sender.Send(new ListTaskCommentsQuery(taskId, page, pageSize), cancellationToken), Ok);

    /// <summary>Notifies the assignees, and the members mentioned as @username.</summary>
    [HttpPost("tasks/{taskId:guid}/comments")]
    [ProducesResponseType<CreatedResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> PostComment(Guid taskId, CommentRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new PostTaskCommentCommand(taskId, request.Content), cancellationToken),
            id => CreatedAtAction(nameof(Comments), new { taskId }, new CreatedResponse(id)));

    /// <summary>The author only. Members newly mentioned are notified.</summary>
    [HttpPut("tasks/{taskId:guid}/comments/{commentId:guid}")]
    public async Task<IActionResult> EditComment(Guid taskId, Guid commentId, CommentRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new EditTaskCommentCommand(taskId, commentId, request.Content), cancellationToken), NoContent);

    /// <summary>The author or a project manager.</summary>
    [HttpDelete("tasks/{taskId:guid}/comments/{commentId:guid}")]
    public async Task<IActionResult> DeleteComment(Guid taskId, Guid commentId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new DeleteTaskCommentCommand(taskId, commentId), cancellationToken), NoContent);

    // ---------- Labels ----------

    [HttpGet("projects/{projectId:guid}/labels")]
    [ProducesResponseType<IReadOnlyList<TaskLabelResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Labels(Guid projectId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new ListTaskLabelsQuery(projectId), cancellationToken), Ok);

    /// <summary>Managers only. color is #RRGGBB.</summary>
    [HttpPost("projects/{projectId:guid}/labels")]
    [ProducesResponseType<CreatedResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> CreateLabel(Guid projectId, LabelRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new CreateTaskLabelCommand(projectId, request.Name, request.Color), cancellationToken),
            id => CreatedAtAction(nameof(Labels), new { projectId }, new CreatedResponse(id)));

    [HttpPut("projects/{projectId:guid}/labels/{labelId:guid}")]
    public async Task<IActionResult> UpdateLabel(Guid projectId, Guid labelId, LabelRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new UpdateTaskLabelCommand(projectId, labelId, request.Name, request.Color), cancellationToken), NoContent);

    /// <summary>Takes the label off every task.</summary>
    [HttpDelete("projects/{projectId:guid}/labels/{labelId:guid}")]
    public async Task<IActionResult> DeleteLabel(Guid projectId, Guid labelId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new DeleteTaskLabelCommand(projectId, labelId), cancellationToken), NoContent);

    public sealed record CreatedResponse(Guid Id);

    public sealed record CreateRequest(
        string Title,
        string? Description,
        TaskPriority? Priority,
        DateTimeOffset? DueDate,
        TaskItemStatus? Status,
        IReadOnlyCollection<Guid>? AssigneeIds,
        IReadOnlyCollection<Guid>? LabelIds);

    public sealed record UpdateRequest(string Title, string? Description, TaskPriority Priority, DateTimeOffset? DueDate);

    public sealed record MoveRequest(TaskItemStatus Status, int Position);

    public sealed record AssigneesRequest(IReadOnlyCollection<Guid> UserIds);

    public sealed record MilestoneLinkRequest(Guid? MilestoneId);

    public sealed record LabelIdsRequest(IReadOnlyCollection<Guid> LabelIds);

    public sealed record ChecklistItemRequest(string Text, bool IsDone = false);

    public sealed record CommentRequest(string Content);

    public sealed record LabelRequest(string Name, string Color);

    public sealed record ListRequest(
        TaskItemStatus? Status = null,
        Guid? AssigneeId = null,
        Guid? LabelId = null,
        string? Search = null,
        int Page = 1,
        int PageSize = Paging.DefaultPageSize,
        Guid? MilestoneId = null);
}
