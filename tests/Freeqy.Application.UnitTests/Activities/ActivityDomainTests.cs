using Freeqy.Domain.Activities;
using Freeqy.Domain.Files;
using Freeqy.Domain.Kanban;
using Freeqy.Domain.Milestones;
using Freeqy.Domain.Projects;

namespace Freeqy.Application.UnitTests.Activities;

public class ActivityDomainTests
{
    private static readonly DateTime Now = new(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
    private readonly Guid _owner = Guid.NewGuid();
    private readonly Guid _projectId = Guid.NewGuid();

    private Project NewProject() =>
        Project.CreateForUser(new ProjectDetails("Freeqy", null, ProjectVisibility.Public, Guid.NewGuid(), []), _owner, Now);

    private ProjectActor Owner(Project project) => project.ActorFor(_owner, null);

    private static BoardScope Scope(Project project) => BoardScope.ForProject(project, null);

    private ActivityEntry Move(Guid actor, Guid taskId, TaskItemStatus status, DateTime at) =>
        ActivityEntry.ForTaskMove(_projectId, actor, taskId, "Login page", status, at);

    // ---------- Entries ----------

    [Theory]
    [InlineData(ActivityType.ProjectStatusChanged, ActivityCategory.Project)]
    [InlineData(ActivityType.ProjectMovedToTeam, ActivityCategory.Project)]
    [InlineData(ActivityType.MemberJoined, ActivityCategory.Members)]
    [InlineData(ActivityType.SupervisorRemoved, ActivityCategory.Members)]
    [InlineData(ActivityType.TaskCreated, ActivityCategory.Tasks)]
    [InlineData(ActivityType.TaskDeleted, ActivityCategory.Tasks)]
    [InlineData(ActivityType.MilestoneApproved, ActivityCategory.Milestones)]
    [InlineData(ActivityType.ResourceDeleted, ActivityCategory.Resources)]
    [InlineData(ActivityType.MeetingCancelled, ActivityCategory.Meetings)]
    public void Every_type_belongs_to_one_category(ActivityType type, ActivityCategory category) =>
        ActivityTypes.CategoryOf(type).ShouldBe(category);

    [Fact]
    public void Every_type_has_a_category_that_its_factory_accepts()
    {
        foreach (var type in Enum.GetValues<ActivityType>())
            Enum.IsDefined(ActivityTypes.CategoryOf(type)).ShouldBeTrue();
    }

    [Fact]
    public void A_factory_refuses_a_type_of_another_category() =>
        Should.Throw<ArgumentException>(() => ActivityEntry.ForProject(_projectId, ActivityType.TaskCreated, _owner, Now));

    [Fact]
    public void A_member_entry_keeps_the_target_only_when_it_is_someone_else()
    {
        var member = Guid.NewGuid();

        var removed = ActivityEntry.ForMember(_projectId, ActivityType.MemberRemoved, _owner, member, Now);
        removed.Category.ShouldBe(ActivityCategory.Members);
        removed.ActorId.ShouldBe(_owner);
        removed.TargetUserId.ShouldBe(member);
        removed.Count.ShouldBe(1);
        removed.OccurredAt.ShouldBe(Now);

        ActivityEntry.ForMember(_projectId, ActivityType.MemberLeft, member, member, Now).TargetUserId.ShouldBeNull();
    }

    [Fact]
    public void A_move_to_done_is_a_completion_and_other_moves_keep_the_column()
    {
        var taskId = Guid.NewGuid();

        var done = Move(_owner, taskId, TaskItemStatus.Done, Now);
        done.Type.ShouldBe(ActivityType.TaskCompleted);
        done.TaskId.ShouldBe(taskId);
        done.Detail.ShouldBeNull();

        var review = Move(_owner, taskId, TaskItemStatus.Review, Now);
        review.Type.ShouldBe(ActivityType.TaskMoved);
        review.Detail.ShouldBe("Review");
        review.Title.ShouldBe("Login page");
    }

    [Fact]
    public void Titles_are_trimmed_and_cut_to_the_limit()
    {
        var entry = ActivityEntry.ForTask(_projectId, ActivityType.TaskCreated, _owner, Guid.NewGuid(), "  " + new string('a', 300) + " ", Now);
        entry.Title!.Length.ShouldBe(ActivityEntry.TitleMaxLength);
        ActivityEntry.ForProject(_projectId, ActivityType.ProjectUpdated, _owner, Now, title: "  ").Title.ShouldBeNull();
    }

    // ---------- Merging task moves ----------

    [Fact]
    public void Moving_the_same_task_again_soon_updates_the_entry()
    {
        var taskId = Guid.NewGuid();
        var entry = Move(_owner, taskId, TaskItemStatus.InProgress, Now);

        entry.TryMergeMove(_owner, taskId, "Login page v2", TaskItemStatus.Review, Now.AddMinutes(4)).ShouldBeTrue();
        entry.TryMergeMove(_owner, taskId, "Login page v2", TaskItemStatus.Todo, Now.AddMinutes(12)).ShouldBeTrue();

        entry.Count.ShouldBe(3);
        entry.Detail.ShouldBe("Todo");
        entry.Title.ShouldBe("Login page v2");
        entry.OccurredAt.ShouldBe(Now.AddMinutes(12));
        entry.CreatedAt.ShouldBe(Now);
    }

    [Fact]
    public void Moves_by_someone_else_of_another_task_to_done_or_too_late_are_new_entries()
    {
        var taskId = Guid.NewGuid();
        var entry = Move(_owner, taskId, TaskItemStatus.InProgress, Now);

        entry.TryMergeMove(Guid.NewGuid(), taskId, "Login page", TaskItemStatus.Review, Now.AddMinutes(1)).ShouldBeFalse();
        entry.TryMergeMove(_owner, Guid.NewGuid(), "Other", TaskItemStatus.Review, Now.AddMinutes(1)).ShouldBeFalse();
        entry.TryMergeMove(_owner, taskId, "Login page", TaskItemStatus.Done, Now.AddMinutes(1)).ShouldBeFalse();
        entry.TryMergeMove(_owner, taskId, "Login page", TaskItemStatus.Review, Now + ActivityEntry.MergeWindow + TimeSpan.FromSeconds(1)).ShouldBeFalse();
        entry.Count.ShouldBe(1);
        entry.Detail.ShouldBe("InProgress");

        // Only plain moves merge: a creation or a completion never takes later moves
        var created = ActivityEntry.ForTask(_projectId, ActivityType.TaskCreated, _owner, taskId, "Login page", Now, "Todo");
        created.TryMergeMove(_owner, taskId, "Login page", TaskItemStatus.Review, Now.AddMinutes(1)).ShouldBeFalse();
        Move(_owner, taskId, TaskItemStatus.Done, Now).TryMergeMove(_owner, taskId, "Login page", TaskItemStatus.Review, Now.AddMinutes(1)).ShouldBeFalse();
    }

    // ---------- Events the log is built from ----------

    [Fact]
    public void Creating_and_moving_a_task_raise_the_events_for_the_log()
    {
        var project = NewProject();
        var scope = Scope(project);
        var task = TaskItem.Create(scope, _owner, new TaskDetails("Login page", null, TaskPriority.Medium, null),
            TaskItemStatus.Todo, null, null, new HashSet<Guid>(), -1, Now).Value;

        var created = task.DomainEvents.OfType<TaskCreated>().ShouldHaveSingleItem();
        created.Title.ShouldBe("Login page");
        created.Status.ShouldBe(TaskItemStatus.Todo);
        created.CreatedById.ShouldBe(_owner);

        task.ClearDomainEvents();
        task.Move(scope, _owner, TaskItemStatus.Done, 0, [task], Now).IsSuccess.ShouldBeTrue();
        var moved = task.DomainEvents.OfType<TaskMoved>().ShouldHaveSingleItem();
        moved.FromStatus.ShouldBe(TaskItemStatus.Todo);
        moved.Status.ShouldBe(TaskItemStatus.Done);

        task.ClearDomainEvents();
        task.Move(scope, _owner, TaskItemStatus.Done, 0, [task], Now).IsSuccess.ShouldBeTrue();
        var reordered = task.DomainEvents.OfType<TaskMoved>().ShouldHaveSingleItem();
        reordered.FromStatus.ShouldBe(reordered.Status);
    }

    [Fact]
    public void The_milestone_flow_raises_created_started_and_reopened()
    {
        var project = NewProject();
        var scope = Scope(project);

        var milestone = Milestone.Create(scope, _owner, new MilestoneDetails(" SRS ", null, null), -1).Value;
        var created = milestone.DomainEvents.OfType<MilestoneCreated>().ShouldHaveSingleItem();
        created.Title.ShouldBe("SRS");
        created.CreatedById.ShouldBe(_owner);

        milestone.Start(scope, _owner).IsSuccess.ShouldBeTrue();
        milestone.Submit(scope, _owner, Now).IsSuccess.ShouldBeTrue();
        milestone.Reopen(scope, _owner).IsSuccess.ShouldBeTrue();
        milestone.DomainEvents.OfType<MilestoneStarted>().ShouldHaveSingleItem().StartedById.ShouldBe(_owner);
        milestone.DomainEvents.OfType<MilestoneReopened>().ShouldHaveSingleItem().ReopenedById.ShouldBe(_owner);

        // The Graduation template is added with the project and isn't logged
        Milestone.ForGraduation(project.Id).ShouldAllBe(m => m.DomainEvents.Count == 0);
    }

    [Fact]
    public void Project_changes_raise_events_and_setting_the_same_status_raises_none()
    {
        var project = NewProject();
        project.DomainEvents.OfType<ProjectCreated>().ShouldHaveSingleItem().CreatedById.ShouldBe(_owner);
        project.ClearDomainEvents();

        project.ChangeStatus(Owner(project), ProjectStatus.Active).IsSuccess.ShouldBeTrue();
        var changed = project.DomainEvents.OfType<ProjectStatusChanged>().ShouldHaveSingleItem();
        changed.FromStatus.ShouldBe(ProjectStatus.Planning);
        changed.Status.ShouldBe(ProjectStatus.Active);

        project.ClearDomainEvents();
        project.ChangeStatus(Owner(project), ProjectStatus.Active).IsSuccess.ShouldBeTrue();
        project.DomainEvents.ShouldBeEmpty();

        project.Update(Owner(project), new ProjectDetails("Freeqy 2", null, ProjectVisibility.Public, Guid.NewGuid(), [])).IsSuccess.ShouldBeTrue();
        project.DomainEvents.OfType<ProjectUpdated>().ShouldHaveSingleItem().UpdatedById.ShouldBe(_owner);

        // A refused change raises nothing
        project.ClearDomainEvents();
        var member = Guid.NewGuid();
        var invitation = project.Invite(Owner(project), member, ProjectRole.Member, Now).Value;
        project.Accept(invitation.Id, member, Now);
        project.ClearDomainEvents();
        project.ChangeStatus(project.ActorFor(member, null), ProjectStatus.Archived).Error.ShouldBe(ProjectErrors.NotAllowed);
        project.DomainEvents.ShouldBeEmpty();
    }

    [Fact]
    public void Adding_and_deleting_a_resource_raise_events_with_its_title()
    {
        var project = NewProject();
        var scope = Scope(project);

        var link = ProjectResource.AddLink(scope, _owner, " Repo ", null, "https://github.com/freeqy/app", 0).Value;
        var added = link.DomainEvents.OfType<ProjectResourceAdded>().ShouldHaveSingleItem();
        added.Title.ShouldBe("Repo");
        added.Kind.ShouldBe(ResourceKind.Link);
        added.ResourceId.ShouldBe(link.Id);

        var file = ProjectResource.AddFile(scope, _owner, null, null, new UploadedFile("raw:freeqy/x.pdf", "srs.pdf", "application/pdf", 10), 1, 0).Value;
        file.DomainEvents.OfType<ProjectResourceAdded>().ShouldHaveSingleItem().Title.ShouldBe("srs.pdf");

        link.ClearDomainEvents();
        link.Delete(scope, Guid.NewGuid()).IsFailure.ShouldBeTrue();
        link.DomainEvents.ShouldBeEmpty();
        link.Delete(scope, _owner).IsSuccess.ShouldBeTrue();
        var deleted = link.DomainEvents.OfType<ProjectResourceDeleted>().ShouldHaveSingleItem();
        deleted.Title.ShouldBe("Repo");
        deleted.DeletedById.ShouldBe(_owner);
    }
}
