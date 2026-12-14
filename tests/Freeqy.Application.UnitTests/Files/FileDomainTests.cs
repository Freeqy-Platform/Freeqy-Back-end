using Freeqy.Domain.Files;
using Freeqy.Domain.Kanban;
using Freeqy.Domain.Messaging;
using Freeqy.Domain.Projects;

namespace Freeqy.Application.UnitTests.Files;

public class FileDomainTests
{
    private static readonly DateTime Now = new(2026, 12, 14, 10, 0, 0, DateTimeKind.Utc);
    private const long MB = 1024 * 1024;
    private const string ProfEmail = "PROF@UNI.EDU";
    private readonly Guid _owner = Guid.NewGuid();

    private Project NewProject() =>
        Project.CreateForUser(new ProjectDetails("Smart Campus", null, ProjectVisibility.Private, Guid.NewGuid(), []), _owner, Now);

    private ProjectActor Owner(Project project) => project.ActorFor(_owner, null);

    private Guid AddMember(Project project)
    {
        var member = Guid.NewGuid();
        var invitation = project.Invite(Owner(project), member, ProjectRole.Member, Now).Value;
        project.Accept(invitation.Id, member, Now).IsSuccess.ShouldBeTrue();
        return member;
    }

    private Guid AddSupervisor(Project project)
    {
        var supervisor = Guid.NewGuid();
        var invitation = project.InviteSupervisor(Owner(project), ProfEmail.ToLowerInvariant(), ProfEmail, Now).Value;
        project.AcceptSupervisorInvitation(invitation.Id, project.ActorFor(supervisor, null), ProfEmail, Now).IsSuccess.ShouldBeTrue();
        return supervisor;
    }

    private static BoardScope Scope(Project project) => BoardScope.ForProject(project, null);

    private static UploadedFile File(long size = MB, string name = "srs.pdf") => new($"raw:projects/{Guid.NewGuid():N}.pdf", name, "application/pdf", size);

    private TaskItem NewTask(BoardScope scope) =>
        TaskItem.Create(scope, _owner, new TaskDetails("Write SRS", null, TaskPriority.Medium, null), TaskItemStatus.Todo, null, null,
            new HashSet<Guid>(), -1, Now).Value;

    // ---------- Project resources ----------

    [Fact]
    public void Any_member_adds_a_link_and_a_file_whose_title_defaults_to_its_name()
    {
        var project = NewProject();
        var member = AddMember(project);
        var scope = Scope(project);

        var link = ProjectResource.AddLink(scope, member, " Repo ", null, " https://github.com/freeqy/app ", 0).Value;
        link.Kind.ShouldBe(ResourceKind.Link);
        link.Title.ShouldBe("Repo");
        link.Url.ShouldBe("https://github.com/freeqy/app");
        link.StorageKey.ShouldBeNull();
        link.CreatedById.ShouldBe(member);

        var file = File(name: "SRS v2.pdf");
        var resource = ProjectResource.AddFile(scope, member, null, " Final draft ", file, 1, 0).Value;
        resource.Kind.ShouldBe(ResourceKind.File);
        resource.Title.ShouldBe("SRS v2.pdf");
        resource.Description.ShouldBe("Final draft");
        resource.StorageKey.ShouldBe(file.StorageKey);
        resource.SizeBytes.ShouldBe(MB);
        resource.Url.ShouldBeNull();
    }

    [Fact]
    public void Supervisors_and_outsiders_cannot_add_resources()
    {
        var project = NewProject();
        var supervisor = AddSupervisor(project);
        var scope = Scope(project);

        scope.CanRead(supervisor).ShouldBeTrue();
        ProjectResource.AddLink(scope, supervisor, "Notes", null, "https://example.com", 0).Error.ShouldBe(TaskErrors.NotAllowed);
        ProjectResource.AddFile(scope, Guid.NewGuid(), null, null, File(), 0, 0).Error.ShouldBe(TaskErrors.NotAllowed);
    }

    [Fact]
    public void A_project_holds_at_most_100_resources_and_250_MB()
    {
        var scope = Scope(NewProject());

        ProjectResource.CheckCanAdd(scope, _owner, ProjectResource.MaxPerProject - 1, 0, 0).ShouldBeNull();
        ProjectResource.AddLink(scope, _owner, "Doc", null, "https://example.com", ProjectResource.MaxPerProject).Error.ShouldBe(ResourceErrors.TooMany);

        var used = FileLimits.MaxProjectBytes - MB;
        ProjectResource.AddFile(scope, _owner, null, null, File(MB), 0, used).IsSuccess.ShouldBeTrue();
        ProjectResource.AddFile(scope, _owner, null, null, File(MB + 1), 0, used).Error.ShouldBe(FileErrors.ProjectStorageFull);
    }

    [Fact]
    public void The_person_who_added_it_or_a_manager_edits_and_deletes()
    {
        var project = NewProject();
        var author = AddMember(project);
        var other = AddMember(project);
        var supervisor = AddSupervisor(project);
        var scope = Scope(project);
        var link = ProjectResource.AddLink(scope, author, "Figma", null, "https://figma.com/a", 0).Value;

        link.Update(scope, other, "Mine now", null, null).Error.ShouldBe(ResourceErrors.NotAllowed);
        link.Delete(scope, supervisor).Error.ShouldBe(TaskErrors.NotAllowed);
        link.CanEdit(scope, other).ShouldBeFalse();

        link.Update(scope, author, "Figma v2", "Screens", "https://figma.com/b").IsSuccess.ShouldBeTrue();
        link.Title.ShouldBe("Figma v2");
        link.Url.ShouldBe("https://figma.com/b");

        link.Update(scope, _owner, "Figma", null, null).IsSuccess.ShouldBeTrue();
        link.Url.ShouldBe("https://figma.com/b");
        link.Delete(scope, _owner).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void A_file_resource_takes_no_url()
    {
        var scope = Scope(NewProject());
        var resource = ProjectResource.AddFile(scope, _owner, "SRS", null, File(), 0, 0).Value;

        resource.Update(scope, _owner, "SRS", null, "https://example.com").Error.ShouldBe(ResourceErrors.NotALink);
    }

    [Fact]
    public void A_member_who_left_can_no_longer_edit_what_they_added()
    {
        var project = NewProject();
        var author = AddMember(project);
        var link = ProjectResource.AddLink(Scope(project), author, "Drive", null, "https://drive.google.com/x", 0).Value;

        project.Leave(author).IsSuccess.ShouldBeTrue();

        link.Delete(Scope(project), author).Error.ShouldBe(TaskErrors.NotAllowed);
    }

    [Fact]
    public void Archived_projects_make_resources_read_only()
    {
        var project = NewProject();
        var scope = Scope(project);
        var link = ProjectResource.AddLink(scope, _owner, "Repo", null, "https://github.com/x", 0).Value;

        project.ChangeStatus(Owner(project), ProjectStatus.Archived).IsSuccess.ShouldBeTrue();
        var archived = Scope(project);

        ProjectResource.AddLink(archived, _owner, "Doc", null, "https://example.com", 1).Error.ShouldBe(TaskErrors.BoardReadOnly);
        link.Update(archived, _owner, "Repo", null, null).Error.ShouldBe(TaskErrors.BoardReadOnly);
        link.Delete(archived, _owner).Error.ShouldBe(TaskErrors.BoardReadOnly);
    }

    // ---------- Task attachments ----------

    [Fact]
    public void Members_attach_files_to_tasks_up_to_20_within_the_project_storage()
    {
        var project = NewProject();
        var member = AddMember(project);
        var scope = Scope(project);
        var task = NewTask(scope);

        var attachment = TaskAttachment.Add(scope, member, task, File(), 0, 0, Now).Value;
        attachment.TaskId.ShouldBe(task.Id);
        attachment.ProjectId.ShouldBe(project.Id);
        attachment.UploadedById.ShouldBe(member);
        attachment.CreatedAt.ShouldBe(Now);

        TaskAttachment.Add(scope, member, task, File(), TaskAttachment.MaxPerTask, 0, Now).Error.ShouldBe(AttachmentErrors.TooManyOnTask);
        TaskAttachment.Add(scope, member, task, File(2 * MB), 0, FileLimits.MaxProjectBytes - MB, Now).Error.ShouldBe(FileErrors.ProjectStorageFull);
    }

    [Fact]
    public void Supervisors_read_task_files_but_never_attach_or_delete_them()
    {
        var project = NewProject();
        var member = AddMember(project);
        var supervisor = AddSupervisor(project);
        var scope = Scope(project);
        var task = NewTask(scope);
        var attachment = TaskAttachment.Add(scope, member, task, File(), 0, 0, Now).Value;

        TaskAttachment.Add(scope, supervisor, task, File(), 1, 0, Now).Error.ShouldBe(TaskErrors.NotAllowed);
        attachment.Delete(scope, supervisor).Error.ShouldBe(TaskErrors.NotAllowed);
    }

    [Fact]
    public void The_uploader_or_a_manager_deletes_a_task_file()
    {
        var project = NewProject();
        var uploader = AddMember(project);
        var other = AddMember(project);
        var scope = Scope(project);
        var attachment = TaskAttachment.Add(scope, uploader, NewTask(scope), File(), 0, 0, Now).Value;

        attachment.Delete(scope, other).Error.ShouldBe(AttachmentErrors.CannotDelete);
        attachment.Delete(scope, uploader).IsSuccess.ShouldBeTrue();
        attachment.Delete(scope, _owner).IsSuccess.ShouldBeTrue();

        project.ChangeStatus(Owner(project), ProjectStatus.Completed).IsSuccess.ShouldBeTrue();
        attachment.Delete(Scope(project), _owner).Error.ShouldBe(TaskErrors.BoardReadOnly);
    }

    // ---------- Message attachments ----------

    [Fact]
    public void A_message_carries_up_to_5_files_and_may_have_no_text()
    {
        var a = Guid.NewGuid();
        var dm = Conversation.StartDirect(a, Guid.NewGuid(), Now).Value;

        var message = dm.Post(a, "  ", Now, [File(), File(name: "notes.pdf")]).Value;
        message.Content.ShouldBe(string.Empty);
        message.Attachments.Count.ShouldBe(2);
        message.Attachments.ShouldAllBe(x => x.MessageId == message.Id && x.ConversationId == dm.Id && x.UploadedById == a && x.ProjectId == null);

        dm.Post(a, " ", Now).Error.ShouldBe(MessagingErrors.EmptyMessage);
        dm.Post(a, "too many", Now, Enumerable.Range(0, Message.MaxAttachments + 1).Select(_ => File()).ToList())
            .Error.ShouldBe(MessagingErrors.TooManyAttachments);
    }

    [Fact]
    public void Files_in_a_project_channel_belong_to_the_project()
    {
        var project = NewProject();
        var general = Conversation.ForProject(project.Id, [_owner], Now);

        var message = general.Post(_owner, "the SRS", Now, [File()]).Value;

        message.Attachments.ShouldHaveSingleItem().ProjectId.ShouldBe(project.Id);
    }

    [Fact]
    public void Deleting_a_message_removes_its_files()
    {
        var a = Guid.NewGuid();
        var dm = Conversation.StartDirect(a, Guid.NewGuid(), Now).Value;
        var message = dm.Post(a, "see attached", Now, [File()]).Value;

        message.Delete(a, Now.AddMinutes(1)).IsSuccess.ShouldBeTrue();

        message.Attachments.ShouldBeEmpty();
        message.IsDeleted.ShouldBeTrue();
    }

    [Fact]
    public void Quota_check_allows_exactly_the_limit()
    {
        FileLimits.CheckQuota(FileLimits.MaxPersonalBytes - MB, MB, FileLimits.MaxPersonalBytes, FileErrors.PersonalStorageFull).ShouldBeNull();
        FileLimits.CheckQuota(FileLimits.MaxPersonalBytes - MB, MB + 1, FileLimits.MaxPersonalBytes, FileErrors.PersonalStorageFull)
            .ShouldBe(FileErrors.PersonalStorageFull);
    }
}
