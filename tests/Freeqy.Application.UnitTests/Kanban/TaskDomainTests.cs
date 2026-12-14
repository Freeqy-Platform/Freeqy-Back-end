using Freeqy.Domain.Kanban;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;

namespace Freeqy.Application.UnitTests.Kanban;

public class TaskDomainTests
{
    private static readonly DateTime Now = new(2026, 12, 14, 10, 0, 0, DateTimeKind.Utc);
    private static readonly HashSet<Guid> NoLabels = [];
    private readonly Guid _owner = Guid.NewGuid();

    private static TaskDetails Details(string title = "  Build login  ", DateTime? due = null) =>
        new(title, " Use JWT ", TaskPriority.High, due);

    private Project NewProject() =>
        Project.CreateForUser(new ProjectDetails("Smart Campus", null, ProjectVisibility.Public, Guid.NewGuid(), []), _owner, Now);

    private Guid AddMember(Project project, ProjectRole role = ProjectRole.Member)
    {
        var member = Guid.NewGuid();
        var invitation = project.Invite(project.ActorFor(_owner, null), member, role, Now).Value;
        project.Accept(invitation.Id, member, Now).IsSuccess.ShouldBeTrue();
        return member;
    }

    private static BoardScope Scope(Project project) => BoardScope.ForProject(project, null);

    private TaskItem NewTask(BoardScope scope, Guid? creator = null, TaskItemStatus status = TaskItemStatus.Todo, int lastPosition = -1,
        IReadOnlyCollection<Guid>? assignees = null, DateTime? due = null) =>
        TaskItem.Create(scope, creator ?? _owner, Details(due: due), status, assignees, null, NoLabels, lastPosition, Now).Value;

    // ---------- Scope ----------

    [Fact]
    public void Board_scope_includes_owning_team_managers_and_is_read_only_for_archived_or_completed_projects()
    {
        var teamOwner = Guid.NewGuid();
        var team = Team.Create("Team", null, TeamVisibility.Public, teamOwner, Now);
        var project = Project.CreateForTeam(
            new ProjectDetails("Team project", null, ProjectVisibility.Private, Guid.NewGuid(), []), team, teamOwner, Now).Value;

        var scope = BoardScope.ForProject(project, team);
        scope.IsMember(teamOwner).ShouldBeTrue();
        scope.CanManage(teamOwner).ShouldBeTrue();
        scope.IsPublic.ShouldBeFalse();
        scope.IsReadOnly.ShouldBeFalse();

        var own = NewProject();
        own.ChangeStatus(own.ActorFor(_owner, null), ProjectStatus.Completed).IsSuccess.ShouldBeTrue();
        Scope(own).IsReadOnly.ShouldBeTrue();
        Scope(own).CanChange(_owner).ShouldBe(TaskErrors.BoardReadOnly);
    }

    // ---------- Create ----------

    [Fact]
    public void Any_member_creates_a_task_at_the_end_of_its_column_and_assignees_are_announced()
    {
        var project = NewProject();
        var member = AddMember(project);
        var scope = Scope(project);

        var created = TaskItem.Create(scope, member, Details(), TaskItemStatus.InProgress, [member, _owner], null, NoLabels, 2, Now);

        created.IsSuccess.ShouldBeTrue();
        var task = created.Value;
        task.Title.ShouldBe("Build login");
        task.Description.ShouldBe("Use JWT");
        task.Position.ShouldBe(3);
        task.Status.ShouldBe(TaskItemStatus.InProgress);
        task.CompletedAt.ShouldBeNull();
        task.Assignees.Select(a => a.UserId).ShouldBe([member, _owner], ignoreOrder: true);
        task.DomainEvents.OfType<TaskChanged>().ShouldHaveSingleItem();
        task.DomainEvents.OfType<TaskAssigned>().ShouldHaveSingleItem().UserIds.ShouldBe([member, _owner], ignoreOrder: true);
    }

    [Fact]
    public void Creating_checks_membership_assignees_and_labels()
    {
        var project = NewProject();
        var scope = Scope(project);
        var outsider = Guid.NewGuid();
        var label = Guid.NewGuid();

        TaskItem.Create(scope, outsider, Details(), TaskItemStatus.Todo, null, null, NoLabels, -1, Now).Error.ShouldBe(TaskErrors.NotAllowed);
        TaskItem.Create(scope, _owner, Details(), TaskItemStatus.Todo, [outsider], null, NoLabels, -1, Now).Error.ShouldBe(TaskErrors.AssigneeNotMember);
        TaskItem.Create(scope, _owner, Details(), TaskItemStatus.Todo, null, [label], NoLabels, -1, Now).Error.ShouldBe(TaskErrors.LabelNotFound);
        TaskItem.Create(scope, _owner, Details(), TaskItemStatus.Todo, null, [label], new HashSet<Guid> { label }, -1, Now).IsSuccess.ShouldBeTrue();

        var six = Enumerable.Range(0, 6).Select(_ => AddMember(project)).ToList();
        TaskItem.Create(Scope(project), _owner, Details(), TaskItemStatus.Todo, six, null, NoLabels, -1, Now).Error.ShouldBe(TaskErrors.TooManyAssignees);
    }

    [Fact]
    public void A_task_created_in_Done_is_completed()
    {
        var task = NewTask(Scope(NewProject()), status: TaskItemStatus.Done);

        task.IsOpen.ShouldBeFalse();
        task.CompletedAt.ShouldBe(Now);
    }

    // ---------- Assign ----------

    [Fact]
    public void Assigning_replaces_the_list_and_announces_only_new_assignees()
    {
        var project = NewProject();
        var first = AddMember(project);
        var second = AddMember(project);
        var scope = Scope(project);
        var task = NewTask(scope, assignees: [first]);
        task.ClearDomainEvents();

        task.Assign(scope, _owner, [first, second]).IsSuccess.ShouldBeTrue();
        task.DomainEvents.OfType<TaskAssigned>().ShouldHaveSingleItem().UserIds.ShouldBe([second]);

        task.ClearDomainEvents();
        task.Assign(scope, _owner, [second]).IsSuccess.ShouldBeTrue();
        task.Assignees.Select(a => a.UserId).ShouldBe([second]);
        task.DomainEvents.OfType<TaskAssigned>().ShouldBeEmpty();
    }

    [Fact]
    public void Former_members_are_unassigned()
    {
        var project = NewProject();
        var member = AddMember(project);
        var task = NewTask(Scope(project), assignees: [member, _owner]);

        project.Leave(member).IsSuccess.ShouldBeTrue();

        task.RemoveAssigneesOutside(Scope(project)).ShouldBe(1);
        task.Assignees.Select(a => a.UserId).ShouldBe([_owner]);
    }

    // ---------- Move ----------

    [Fact]
    public void Moving_inside_a_column_renumbers_it()
    {
        var scope = Scope(NewProject());
        var a = NewTask(scope, lastPosition: -1);
        var b = NewTask(scope, lastPosition: 0);
        var c = NewTask(scope, lastPosition: 1);

        c.Move(scope, _owner, TaskItemStatus.Todo, 0, [a, b, c], Now).IsSuccess.ShouldBeTrue();

        new[] { c, a, b }.Select(t => t.Position).ShouldBe([0, 1, 2]);
        c.DomainEvents.OfType<TaskMoved>().ShouldHaveSingleItem().Position.ShouldBe(0);
    }

    [Fact]
    public void Moving_to_another_column_closes_the_gap_and_marks_completion()
    {
        var scope = Scope(NewProject());
        var a = NewTask(scope, lastPosition: -1);
        var b = NewTask(scope, lastPosition: 0);
        var done = NewTask(scope, status: TaskItemStatus.Done, lastPosition: -1);

        // Past the end means last
        a.Move(scope, _owner, TaskItemStatus.Done, 99, [a, b, done], Now).IsSuccess.ShouldBeTrue();

        a.Status.ShouldBe(TaskItemStatus.Done);
        a.Position.ShouldBe(1);
        a.CompletedAt.ShouldBe(Now);
        b.Position.ShouldBe(0);
        done.Position.ShouldBe(0);
        a.DomainEvents.OfType<TaskMoved>().ShouldHaveSingleItem().Position.ShouldBe(1);

        a.Move(scope, _owner, TaskItemStatus.Review, 0, [a, done], Now).IsSuccess.ShouldBeTrue();
        a.CompletedAt.ShouldBeNull();
        a.IsOpen.ShouldBeTrue();
    }

    [Fact]
    public void Moving_refuses_outsiders_read_only_boards_and_bad_input()
    {
        var project = NewProject();
        var scope = Scope(project);
        var task = NewTask(scope);

        task.Move(scope, Guid.NewGuid(), TaskItemStatus.Done, 0, [task], Now).Error.ShouldBe(TaskErrors.NotAllowed);
        task.Move(scope, _owner, TaskItemStatus.Done, -1, [task], Now).Error.ShouldBe(TaskErrors.InvalidPosition);
        task.Move(scope, _owner, (TaskItemStatus)9, 0, [task], Now).Error.ShouldBe(TaskErrors.InvalidStatus);

        project.ChangeStatus(project.ActorFor(_owner, null), ProjectStatus.Archived).IsSuccess.ShouldBeTrue();
        task.Move(Scope(project), _owner, TaskItemStatus.Done, 0, [task], Now).Error.ShouldBe(TaskErrors.BoardReadOnly);
    }

    // ---------- Delete ----------

    [Fact]
    public void The_creator_or_a_manager_deletes()
    {
        var project = NewProject();
        var creator = AddMember(project);
        var other = AddMember(project);
        var lead = AddMember(project, ProjectRole.Lead);
        var scope = Scope(project);
        var task = NewTask(scope, creator);

        task.Delete(scope, other).Error.ShouldBe(TaskErrors.CannotDelete);
        task.Delete(scope, Guid.NewGuid()).Error.ShouldBe(TaskErrors.NotAllowed);
        task.CanDelete(scope, creator).ShouldBeTrue();
        task.CanDelete(scope, lead).ShouldBeTrue();
        task.Delete(scope, lead).IsSuccess.ShouldBeTrue();
        task.DomainEvents.OfType<TaskDeleted>().ShouldHaveSingleItem().DeletedById.ShouldBe(lead);

        // A creator who left can't delete any more
        project.Leave(creator).IsSuccess.ShouldBeTrue();
        task.CanDelete(Scope(project), creator).ShouldBeFalse();
    }

    // ---------- Checklist ----------

    [Fact]
    public void Checklist_items_are_added_updated_removed_and_limited()
    {
        var scope = Scope(NewProject());
        var task = NewTask(scope);

        var item = task.AddChecklistItem(scope, _owner, "  Write tests ").Value;
        item.Text.ShouldBe("Write tests");
        task.UpdateChecklistItem(scope, _owner, item.Id, "Write more tests", true).IsSuccess.ShouldBeTrue();
        item.IsDone.ShouldBeTrue();
        task.UpdateChecklistItem(scope, _owner, Guid.NewGuid(), "x", false).Error.ShouldBe(TaskErrors.ChecklistItemNotFound);
        task.RemoveChecklistItem(scope, _owner, item.Id).IsSuccess.ShouldBeTrue();
        task.Checklist.ShouldBeEmpty();

        for (var i = 0; i < TaskItem.MaxChecklistItems; i++)
            task.AddChecklistItem(scope, _owner, $"Item {i}").IsSuccess.ShouldBeTrue();
        task.AddChecklistItem(scope, _owner, "One too many").Error.ShouldBe(TaskErrors.TooManyChecklistItems);
    }

    // ---------- Reminders ----------

    [Fact]
    public void Reminder_goes_out_once_for_open_tasks_due_soon_and_rearms_when_the_date_changes()
    {
        var project = NewProject();
        var member = AddMember(project);
        var scope = Scope(project);
        var lead = TimeSpan.FromHours(24);
        var task = NewTask(scope, assignees: [member], due: Now.AddHours(30));

        task.SendReminderIfDue(Now, lead).ShouldBeFalse();
        task.SendReminderIfDue(Now.AddHours(10), lead).ShouldBeTrue();
        task.DomainEvents.OfType<TaskDueSoon>().ShouldHaveSingleItem().AssigneeIds.ShouldBe([member]);
        task.SendReminderIfDue(Now.AddHours(11), lead).ShouldBeFalse();

        task.Update(scope, _owner, Details(due: Now.AddHours(40))).IsSuccess.ShouldBeTrue();
        task.ReminderSentAt.ShouldBeNull();

        task.Move(scope, _owner, TaskItemStatus.Done, 0, [task], Now).IsSuccess.ShouldBeTrue();
        task.SendReminderIfDue(Now.AddHours(20), lead).ShouldBeFalse();
    }

    // ---------- Labels ----------

    [Fact]
    public void Only_managers_manage_labels_and_colors_are_normalized()
    {
        var project = NewProject();
        var member = AddMember(project);
        var scope = Scope(project);

        TaskLabel.Create(scope, member, "Bug", "#ff0000").Error.ShouldBe(TaskLabelErrors.NotAllowed);
        TaskLabel.Create(scope, Guid.NewGuid(), "Bug", "#ff0000").Error.ShouldBe(TaskErrors.NotAllowed);

        var label = TaskLabel.Create(scope, _owner, "  Bug ", "#ff00aa").Value;
        label.Name.ShouldBe("Bug");
        label.NormalizedName.ShouldBe("BUG");
        label.Color.ShouldBe("#FF00AA");

        TaskLabel.IsColor("#12ab9F").ShouldBeTrue();
        TaskLabel.IsColor("red").ShouldBeFalse();
        TaskLabel.IsColor("#12345").ShouldBeFalse();
    }

    // ---------- Comments ----------

    [Fact]
    public void Mentions_are_read_from_the_content()
    {
        TaskComment.MentionedUserNames("Hi @mona and @Omar_1, also @mona. mail me at a@b.com @x-")
            .ShouldBe(["mona", "Omar_1", "x"]);
        TaskComment.MentionedUserNames("no mentions here").ShouldBeEmpty();
    }

    [Fact]
    public void Comments_notify_assignees_and_member_mentions_and_only_the_author_edits()
    {
        var project = NewProject();
        var assignee = AddMember(project);
        var mentioned = AddMember(project);
        var lead = AddMember(project, ProjectRole.Lead);
        var scope = Scope(project);
        var task = NewTask(scope, assignees: [assignee]);
        var outsider = Guid.NewGuid();

        var comment = TaskComment.Post(scope, task, _owner, " Looks good ", [mentioned, outsider]).Value;
        comment.Content.ShouldBe("Looks good");
        var posted = comment.DomainEvents.OfType<TaskCommentPosted>().ShouldHaveSingleItem();
        posted.AssigneeIds.ShouldBe([assignee]);
        posted.MentionedIds.ShouldBe([mentioned]);

        comment.Edit(scope, lead, "x", [], [], Now).Error.ShouldBe(TaskCommentErrors.NotAuthor);
        comment.Edit(scope, _owner, "Ping", [mentioned, lead], [mentioned], Now).IsSuccess.ShouldBeTrue();
        comment.EditedAt.ShouldBe(Now);
        comment.DomainEvents.OfType<TaskCommentEdited>().ShouldHaveSingleItem().NewlyMentionedIds.ShouldBe([lead]);

        comment.Delete(scope, assignee).Error.ShouldBe(TaskCommentErrors.CannotDelete);
        comment.Delete(scope, lead).IsSuccess.ShouldBeTrue();
    }
}
