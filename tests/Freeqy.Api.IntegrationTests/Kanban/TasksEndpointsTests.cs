using System.Net;
using Freeqy.Api.IntegrationTests.Infrastructure;
using Freeqy.Api.IntegrationTests.Messaging;
using Freeqy.Api.IntegrationTests.Notifications;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Kanban;
using Freeqy.Domain.Kanban;
using Freeqy.Domain.Notifications;
using Freeqy.Infrastructure.Persistence;
using Mediator;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Freeqy.Api.IntegrationTests.Kanban;

[Collection(ApiCollection.Name)]
public sealed class TasksEndpointsTests(FreeqyApiFactory factory)
{
    private readonly MessagingScenario _s = new(factory);

    // ---------- Happy paths ----------

    [Fact]
    public async Task Member_creates_a_task_with_assignees_and_labels_and_assignees_are_notified()
    {
        var owner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync("Mona", "Member");
        var assignee = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        await MessagingScenario.JoinProject(owner, projectId, member);
        await MessagingScenario.JoinProject(owner, projectId, assignee);
        var labelId = await TasksScenario.CreateLabel(owner, projectId, "Backend", "#1e90ff");
        await NotificationsScenario.ClearAll(owner, member, assignee);

        var dueDate = DateTimeOffset.UtcNow.AddDays(3);
        var taskId = await TasksScenario.Create(member, projectId, new
        {
            title = "Build login",
            description = "JWT + refresh",
            priority = "High",
            dueDate,
            assigneeIds = new[] { assignee.Id, member.Id },
            labelIds = new[] { labelId }
        });

        var task = await TasksScenario.Get(assignee, taskId);
        task.Title.ShouldBe("Build login");
        task.Status.ShouldBe(TaskItemStatus.Todo);
        task.Priority.ShouldBe(TaskPriority.High);
        task.DueDate!.Value.Kind.ShouldBe(DateTimeKind.Utc);
        task.DueDate.Value.ShouldBe(dueDate.UtcDateTime, TimeSpan.FromMilliseconds(1));
        task.CreatedBy.UserId.ShouldBe(member.Id);
        task.Assignees.Select(a => a.UserId).ShouldBe([assignee.Id, member.Id], ignoreOrder: true);
        task.Labels.ShouldHaveSingleItem().Color.ShouldBe("#1E90FF");
        task.CanDelete.ShouldBeFalse();
        (await TasksScenario.Get(owner, taskId)).CanDelete.ShouldBeTrue();

        // The creator assigned themself: only the other assignee hears about it
        var notification = (await NotificationsScenario.List(assignee)).Items.ShouldHaveSingleItem();
        notification.Type.ShouldBe(NotificationType.TaskAssigned);
        notification.TaskId.ShouldBe(taskId);
        notification.ProjectId.ShouldBe(projectId);
        notification.Body.ShouldStartWith("Mona Member assigned you to \"Build login\"");
        (await NotificationsScenario.Types(member)).ShouldBeEmpty();

        var board = await TasksScenario.Board(owner, projectId);
        board.Labels.ShouldHaveSingleItem().Name.ShouldBe("Backend");
        board.CanManage.ShouldBeTrue();
        board.IsReadOnly.ShouldBeFalse();
        board.Columns.Select(c => c.Status).ShouldBe([TaskItemStatus.Todo, TaskItemStatus.InProgress, TaskItemStatus.Review, TaskItemStatus.Done]);
        board.Columns[0].Tasks.ShouldHaveSingleItem().Id.ShouldBe(taskId);

        (await TasksScenario.Mine(assignee)).Items.Select(t => t.Id).ShouldBe([taskId]);
        (await TasksScenario.Board(owner, projectId, $"assigneeId={owner.Id}")).Columns[0].Tasks.ShouldBeEmpty();
        (await TasksScenario.Board(owner, projectId, $"labelId={labelId}")).Columns[0].Tasks.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Moving_tasks_reorders_the_columns()
    {
        var owner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        await MessagingScenario.JoinProject(owner, projectId, member);
        var a = await TasksScenario.Create(owner, projectId, new { title = "A" });
        var b = await TasksScenario.Create(owner, projectId, new { title = "B" });
        var c = await TasksScenario.Create(owner, projectId, new { title = "C" });

        (await member.Client.PostJsonAsync($"/api/v1/tasks/{c}/move", new { status = "Todo", position = 0 })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await member.Client.PostJsonAsync($"/api/v1/tasks/{a}/move", new { status = "Done", position = 5 })).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var board = await TasksScenario.Board(member, projectId);
        board.Columns[0].Tasks.Select(t => (t.Id, t.Position)).ShouldBe([(c, 0), (b, 1)]);
        var done = board.Columns[3].Tasks.ShouldHaveSingleItem();
        done.Id.ShouldBe(a);
        done.CompletedAt.ShouldNotBeNull();

        var list = await TasksScenario.List(member, projectId, "status=Done");
        list.TotalCount.ShouldBe(1);
        (await TasksScenario.List(member, projectId, "search=B")).Items.ShouldHaveSingleItem().Id.ShouldBe(b);
        // Done tasks only show in "mine" on request
        (await TasksScenario.Mine(owner)).Items.ShouldBeEmpty();
    }

    [Fact]
    public async Task Details_assignees_labels_and_checklist_change()
    {
        var owner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        await MessagingScenario.JoinProject(owner, projectId, member);
        var bug = await TasksScenario.CreateLabel(owner, projectId, "Bug", "#FF0000");
        var taskId = await TasksScenario.Create(owner, projectId, new { title = "Draft" });

        (await member.Client.PutJsonAsync($"/api/v1/tasks/{taskId}", new { title = "Final", description = "Ready", priority = "Urgent" }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await member.Client.PutJsonAsync($"/api/v1/tasks/{taskId}/assignees", new { userIds = new[] { member.Id } }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await member.Client.PutJsonAsync($"/api/v1/tasks/{taskId}/labels", new { labelIds = new[] { bug } }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var add = await member.Client.PostJsonAsync($"/api/v1/tasks/{taskId}/checklist", new { text = "Write tests" });
        add.StatusCode.ShouldBe(HttpStatusCode.Created);
        var itemId = (await add.ReadAsync<IdResponse>()).Id;
        await member.Client.PostJsonAsync($"/api/v1/tasks/{taskId}/checklist", new { text = "Review" });
        (await member.Client.PutJsonAsync($"/api/v1/tasks/{taskId}/checklist/{itemId}", new { text = "Write tests", isDone = true }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var task = await TasksScenario.Get(owner, taskId);
        task.Title.ShouldBe("Final");
        task.Priority.ShouldBe(TaskPriority.Urgent);
        task.Assignees.ShouldHaveSingleItem().UserId.ShouldBe(member.Id);
        task.Labels.ShouldHaveSingleItem().Id.ShouldBe(bug);
        task.Checklist.Select(i => (i.Text, i.IsDone)).ShouldBe([("Write tests", true), ("Review", false)]);

        var card = (await TasksScenario.Board(owner, projectId)).Columns[0].Tasks.ShouldHaveSingleItem();
        (card.ChecklistTotal, card.ChecklistDone).ShouldBe((2, 1));

        (await member.Client.DeleteAsync($"/api/v1/tasks/{taskId}/checklist/{itemId}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await TasksScenario.Get(owner, taskId)).Checklist.ShouldHaveSingleItem().Text.ShouldBe("Review");

        // Deleting a label takes it off the task
        (await owner.Client.DeleteAsync($"/api/v1/projects/{projectId}/labels/{bug}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await TasksScenario.Get(owner, taskId)).Labels.ShouldBeEmpty();
    }

    [Fact]
    public async Task Comments_notify_assignees_and_mentioned_members()
    {
        var owner = await factory.CreateUserAsync("Omar", "Owner");
        var assignee = await factory.CreateUserAsync();
        var mentioned = await factory.CreateUserAsync();
        var lead = await factory.CreateUserAsync();
        var outsider = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        await MessagingScenario.JoinProject(owner, projectId, assignee);
        await MessagingScenario.JoinProject(owner, projectId, mentioned);
        await MessagingScenario.JoinProject(owner, projectId, lead, "Lead");
        var taskId = await TasksScenario.Create(owner, projectId, new { title = "API docs", assigneeIds = new[] { assignee.Id } });
        await NotificationsScenario.ClearAll(owner, assignee, mentioned, lead, outsider);

        var post = await owner.Client.PostJsonAsync($"/api/v1/tasks/{taskId}/comments",
            new { content = $"@{mentioned.UserName} and @{outsider.UserName}: please review" });
        post.StatusCode.ShouldBe(HttpStatusCode.Created, await post.Content.ReadAsStringAsync());
        var commentId = (await post.ReadAsync<IdResponse>()).Id;

        (await NotificationsScenario.Types(assignee)).ShouldBe([NotificationType.TaskCommented]);
        var mention = (await NotificationsScenario.List(mentioned)).Items.ShouldHaveSingleItem();
        mention.Type.ShouldBe(NotificationType.TaskMentioned);
        mention.Body.ShouldStartWith("Omar Owner mentioned you on \"API docs\"");
        (await NotificationsScenario.Types(outsider)).ShouldBeEmpty();
        (await NotificationsScenario.Types(lead)).ShouldBeEmpty();

        // Only the author edits; mentions added by the edit are notified
        var notAuthor = await lead.Client.PutJsonAsync($"/api/v1/tasks/{taskId}/comments/{commentId}", new { content = "x" });
        notAuthor.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await notAuthor.ErrorCodeAsync()).ShouldBe("TaskComment.NotAuthor");
        (await owner.Client.PutJsonAsync($"/api/v1/tasks/{taskId}/comments/{commentId}",
            new { content = $"@{mentioned.UserName} @{lead.UserName} please review" })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await NotificationsScenario.Types(lead)).ShouldBe([NotificationType.TaskMentioned]);
        (await NotificationsScenario.Types(mentioned)).ShouldBe([NotificationType.TaskMentioned]);

        var comments = await TasksScenario.Comments(assignee, taskId);
        var comment = comments.Items.ShouldHaveSingleItem();
        comment.Author.UserId.ShouldBe(owner.Id);
        comment.EditedAt.ShouldNotBeNull();
        comment.CanEdit.ShouldBeFalse();
        comment.CanDelete.ShouldBeFalse();
        (await TasksScenario.Get(owner, taskId)).CommentCount.ShouldBe(1);

        var cantDelete = await assignee.Client.DeleteAsync($"/api/v1/tasks/{taskId}/comments/{commentId}");
        cantDelete.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await cantDelete.ErrorCodeAsync()).ShouldBe("TaskComment.CannotDelete");
        (await lead.Client.DeleteAsync($"/api/v1/tasks/{taskId}/comments/{commentId}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await TasksScenario.Comments(assignee, taskId)).Items.ShouldBeEmpty();
    }

    [Fact]
    public async Task Creator_or_manager_deletes_and_deleted_tasks_disappear()
    {
        var owner = await factory.CreateUserAsync();
        var creator = await factory.CreateUserAsync();
        var other = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        await MessagingScenario.JoinProject(owner, projectId, creator);
        await MessagingScenario.JoinProject(owner, projectId, other);
        var taskId = await TasksScenario.Create(creator, projectId, new { title = "Temp", assigneeIds = new[] { other.Id } });

        var forbidden = await other.Client.DeleteAsync($"/api/v1/tasks/{taskId}");
        forbidden.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await forbidden.ErrorCodeAsync()).ShouldBe("Task.CannotDelete");

        (await creator.Client.DeleteAsync($"/api/v1/tasks/{taskId}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var gone = await creator.Client.GetAsync($"/api/v1/tasks/{taskId}");
        gone.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await gone.ErrorCodeAsync()).ShouldBe("Task.NotFound");
        (await TasksScenario.Board(owner, projectId)).Columns.SelectMany(c => c.Tasks).ShouldBeEmpty();
        (await TasksScenario.Mine(other)).Items.ShouldBeEmpty();

        // Soft delete: the row and its assignees stay
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var row = await db.TaskItems.IgnoreQueryFilters().Include(t => t.Assignees).SingleAsync(t => t.Id == taskId);
        row.DeletedAt.ShouldNotBeNull();
        row.Assignees.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Leaving_the_project_unassigns_the_user()
    {
        var owner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        await MessagingScenario.JoinProject(owner, projectId, member);
        var taskId = await TasksScenario.Create(owner, projectId, new { title = "Shared", assigneeIds = new[] { member.Id, owner.Id } });

        (await member.Client.PostAsync($"/api/v1/projects/{projectId}/leave", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await TasksScenario.Get(owner, taskId)).Assignees.ShouldHaveSingleItem().UserId.ShouldBe(owner.Id);
        (await TasksScenario.Mine(member)).Items.ShouldBeEmpty();
    }

    [Fact]
    public async Task Archived_or_completed_projects_have_a_read_only_board()
    {
        var owner = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        var taskId = await TasksScenario.Create(owner, projectId, new { title = "Before" });

        (await owner.Client.PutJsonAsync($"/api/v1/projects/{projectId}/status", new { status = "Completed" })).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await TasksScenario.Board(owner, projectId)).IsReadOnly.ShouldBeTrue();
        var create = await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/tasks", new { title = "After" });
        create.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await create.ErrorCodeAsync()).ShouldBe("Task.BoardReadOnly");
        (await owner.Client.PostJsonAsync($"/api/v1/tasks/{taskId}/move", new { status = "Done", position = 0 })).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await owner.Client.DeleteAsync($"/api/v1/tasks/{taskId}")).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/labels", new { name = "Late", color = "#000000" }))
            .StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Due_date_reminder_goes_out_once_to_the_assignees()
    {
        var owner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        await MessagingScenario.JoinProject(owner, projectId, member);
        var taskId = await TasksScenario.Create(owner, projectId,
            new { title = "Submit SRS", dueDate = DateTimeOffset.UtcNow.AddHours(10), assigneeIds = new[] { member.Id } });
        await TasksScenario.Create(owner, projectId, new { title = "Later", dueDate = DateTimeOffset.UtcNow.AddDays(5), assigneeIds = new[] { member.Id } });
        await NotificationsScenario.ClearAll(owner, member);

        await TasksScenario.SendReminders(factory);
        await TasksScenario.SendReminders(factory);

        var reminder = (await NotificationsScenario.List(member)).Items.ShouldHaveSingleItem();
        reminder.Type.ShouldBe(NotificationType.TaskDueSoon);
        reminder.TaskId.ShouldBe(taskId);
        reminder.Body.ShouldStartWith("\"Submit SRS\"");
        (await NotificationsScenario.Types(owner)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Labels_are_managed_by_managers_with_unique_names()
    {
        var owner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        await MessagingScenario.JoinProject(owner, projectId, member);

        var notManager = await member.Client.PostJsonAsync($"/api/v1/projects/{projectId}/labels", new { name = "Bug", color = "#FF0000" });
        notManager.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await notManager.ErrorCodeAsync()).ShouldBe("TaskLabel.NotAllowed");

        var bug = await TasksScenario.CreateLabel(owner, projectId, "Bug", "#FF0000");
        var duplicate = await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/labels", new { name = " bug ", color = "#00FF00" });
        duplicate.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await duplicate.ErrorCodeAsync()).ShouldBe("TaskLabel.DuplicateName");

        var badColor = await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/labels", new { name = "UI", color = "blue" });
        badColor.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        (await owner.Client.PutJsonAsync($"/api/v1/projects/{projectId}/labels/{bug}", new { name = "Defect", color = "#aa0000" }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var labels = await (await member.Client.GetAsync($"/api/v1/projects/{projectId}/labels")).ReadAsync<List<TaskLabelResponse>>();
        labels.ShouldHaveSingleItem().ShouldBe(new TaskLabelResponse(bug, "Defect", "#AA0000"));

        // A label of another project can't go on this project's tasks
        var otherProject = await _s.CreateProject(owner);
        var foreign = await TasksScenario.CreateLabel(owner, otherProject, "Foreign", "#123456");
        var taskId = await TasksScenario.Create(owner, projectId, new { title = "T" });
        var wrong = await owner.Client.PutJsonAsync($"/api/v1/tasks/{taskId}/labels", new { labelIds = new[] { foreign } });
        wrong.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await wrong.ErrorCodeAsync()).ShouldBe("Task.LabelNotFound");
    }

    // ---------- Errors ----------

    [Fact]
    public async Task Anonymous_callers_get_401()
    {
        var anonymous = factory.CreateClient();

        (await anonymous.GetAsync($"/api/v1/projects/{Guid.NewGuid()}/board")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync($"/api/v1/tasks/{Guid.NewGuid()}")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync("/api/v1/tasks/mine")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.PostJsonAsync($"/api/v1/projects/{Guid.NewGuid()}/tasks", new { title = "x" })).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Outsiders_of_public_projects_get_403()
    {
        var owner = await factory.CreateUserAsync();
        var outsider = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        var taskId = await TasksScenario.Create(owner, projectId, new { title = "Public task" });

        var board = await outsider.Client.GetAsync($"/api/v1/projects/{projectId}/board");
        board.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await board.ErrorCodeAsync()).ShouldBe("Task.NotAllowed");
        (await outsider.Client.GetAsync($"/api/v1/tasks/{taskId}")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await outsider.Client.PostJsonAsync($"/api/v1/projects/{projectId}/tasks", new { title = "x" })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await outsider.Client.PostJsonAsync($"/api/v1/tasks/{taskId}/comments", new { content = "hi" })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Private_projects_unknown_ids_and_bad_input()
    {
        var owner = await factory.CreateUserAsync();
        var outsider = await factory.CreateUserAsync();
        var stranger = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner, visibility: "Private");
        var taskId = await TasksScenario.Create(owner, projectId, new { title = "Secret" });

        // Private projects never reveal themselves or their tasks
        var board = await outsider.Client.GetAsync($"/api/v1/projects/{projectId}/board");
        board.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await board.ErrorCodeAsync()).ShouldBe("Project.NotFound");
        var get = await outsider.Client.GetAsync($"/api/v1/tasks/{taskId}");
        get.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await get.ErrorCodeAsync()).ShouldBe("Task.NotFound");
        (await outsider.Client.DeleteAsync($"/api/v1/tasks/{taskId}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await outsider.Client.GetAsync($"/api/v1/projects/{projectId}/labels")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        (await owner.Client.GetAsync($"/api/v1/tasks/{Guid.NewGuid()}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await owner.Client.GetAsync($"/api/v1/projects/{Guid.NewGuid()}/board")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await owner.Client.DeleteAsync($"/api/v1/tasks/{taskId}/comments/{Guid.NewGuid()}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var notMember = await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/tasks", new { title = "x", assigneeIds = new[] { stranger.Id } });
        notMember.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await notMember.ErrorCodeAsync()).ShouldBe("Task.AssigneeNotMember");

        var tooLong = await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/tasks", new { title = new string('x', 201) });
        tooLong.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await tooLong.ErrorCodeAsync()).ShouldBe("Validation.Failed");
    }

    private sealed record IdResponse(Guid Id);
}

internal static class TasksScenario
{
    private sealed record IdResponse(Guid Id);

    public static async Task<Guid> Create(TestAccount user, Guid projectId, object body)
    {
        var response = await user.Client.PostJsonAsync($"/api/v1/projects/{projectId}/tasks", body);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.ReadAsync<IdResponse>()).Id;
    }

    public static async Task<Guid> CreateLabel(TestAccount user, Guid projectId, string name, string color)
    {
        var response = await user.Client.PostJsonAsync($"/api/v1/projects/{projectId}/labels", new { name, color });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.ReadAsync<IdResponse>()).Id;
    }

    public static async Task<TaskDetailsResponse> Get(TestAccount user, Guid taskId) =>
        await (await user.Client.GetAsync($"/api/v1/tasks/{taskId}")).ReadAsync<TaskDetailsResponse>();

    public static async Task<BoardResponse> Board(TestAccount user, Guid projectId, string query = "") =>
        await (await user.Client.GetAsync($"/api/v1/projects/{projectId}/board?{query}")).ReadAsync<BoardResponse>();

    public static async Task<PagedResponse<TaskCardResponse>> List(TestAccount user, Guid projectId, string query = "") =>
        await (await user.Client.GetAsync($"/api/v1/projects/{projectId}/tasks?{query}")).ReadAsync<PagedResponse<TaskCardResponse>>();

    public static async Task<PagedResponse<TaskCardResponse>> Mine(TestAccount user) =>
        await (await user.Client.GetAsync("/api/v1/tasks/mine?pageSize=100")).ReadAsync<PagedResponse<TaskCardResponse>>();

    public static async Task<PagedResponse<TaskCommentResponse>> Comments(TestAccount user, Guid taskId) =>
        await (await user.Client.GetAsync($"/api/v1/tasks/{taskId}/comments")).ReadAsync<PagedResponse<TaskCommentResponse>>();

    public static async Task SendReminders(FreeqyApiFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<ISender>().Send(new SendTaskRemindersCommand())).IsSuccess.ShouldBeTrue();
    }
}
