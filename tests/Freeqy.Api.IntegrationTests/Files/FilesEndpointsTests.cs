using System.Net;
using System.Net.Http.Headers;
using Freeqy.Api.IntegrationTests.Infrastructure;
using Freeqy.Api.IntegrationTests.Kanban;
using Freeqy.Api.IntegrationTests.Messaging;
using Freeqy.Api.IntegrationTests.Milestones;
using Freeqy.Application.Features.Files;
using Freeqy.Application.Features.Messaging;
using Freeqy.Domain.Files;

namespace Freeqy.Api.IntegrationTests.Files;

[Collection(ApiCollection.Name)]
public sealed class FilesEndpointsTests(FreeqyApiFactory factory)
{
    private readonly MessagingScenario _s = new(factory);

    // ---------- Project resources ----------

    [Fact]
    public async Task Members_share_links_and_files_with_signed_download_links()
    {
        var owner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var other = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        await MessagingScenario.JoinProject(owner, projectId, member);
        await MessagingScenario.JoinProject(owner, projectId, other);

        var linkId = await FilesScenario.AddLink(member, projectId, new { title = "Repo", url = "https://github.com/freeqy/app", description = "Code" });
        var fileId = await FilesScenario.UploadResource(member, projectId, FilesScenario.Pdf, "C:\\Users\\me\\SRS v1.pdf", title: null, description: "Draft");

        var list = await FilesScenario.Resources(other, projectId);
        list.Items.Select(r => r.Id).ShouldBe([fileId, linkId]);
        list.ResourceCount.ShouldBe(2);
        list.MaxResources.ShouldBe(ProjectResource.MaxPerProject);
        list.UsedBytes.ShouldBe(FilesScenario.Pdf.Length);
        list.MaxBytes.ShouldBe(FileLimits.MaxProjectBytes);
        list.CanAdd.ShouldBeTrue();

        var link = list.Items.Single(r => r.Id == linkId);
        link.Kind.ShouldBe(ResourceKind.Link);
        link.Url.ShouldBe("https://github.com/freeqy/app");
        link.File.ShouldBeNull();
        link.CanEdit.ShouldBeFalse();

        // The title defaults to the cleaned file name; the type comes from the bytes
        var file = await FilesScenario.Resource(member, fileId);
        file.Title.ShouldBe("SRS v1.pdf");
        file.Description.ShouldBe("Draft");
        file.CreatedBy.UserId.ShouldBe(member.Id);
        file.CanEdit.ShouldBeTrue();
        file.File!.FileName.ShouldBe("SRS v1.pdf");
        file.File.ContentType.ShouldBe("application/pdf");
        file.File.SizeBytes.ShouldBe(FilesScenario.Pdf.Length);
        file.File.DownloadUrlExpiresAt.ShouldBeInRange(DateTime.UtcNow.AddMinutes(55), DateTime.UtcNow.AddMinutes(65));
        var key = InMemoryFileStorage.KeyOf(file.File.DownloadUrl);
        key.ShouldStartWith($"raw:projects/{projectId}/resources/");
        factory.Files.Read(key).ShouldBe(FilesScenario.Pdf);

        // Another member can't change it; the author and managers can
        var denied = await other.Client.PutJsonAsync($"/api/v1/resources/{linkId}", new { title = "Mine" });
        denied.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await denied.ErrorCodeAsync()).ShouldBe("Resource.NotAllowed");
        (await other.Client.DeleteAsync($"/api/v1/resources/{fileId}")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        (await member.Client.PutJsonAsync($"/api/v1/resources/{linkId}", new { title = "Repo v2", url = "https://gitlab.com/freeqy/app" }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await FilesScenario.Resource(owner, linkId)).Url.ShouldBe("https://gitlab.com/freeqy/app");
        var noUrlOnFile = await member.Client.PutJsonAsync($"/api/v1/resources/{fileId}", new { title = "SRS", url = "https://example.com" });
        noUrlOnFile.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await noUrlOnFile.ErrorCodeAsync()).ShouldBe("Resource.NotALink");

        (await member.Client.DeleteAsync($"/api/v1/resources/{fileId}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        factory.Files.Exists(key).ShouldBeFalse();
        (await owner.Client.DeleteAsync($"/api/v1/resources/{linkId}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await member.Client.GetAsync($"/api/v1/resources/{fileId}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await FilesScenario.Resources(owner, projectId)).UsedBytes.ShouldBe(0);
    }

    [Fact]
    public async Task Files_of_the_wrong_type_or_size_are_refused_before_anything_is_stored()
    {
        var owner = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        var stored = factory.Files.Count;

        var renamed = await FilesScenario.PostResourceFile(owner, projectId, FilesScenario.Exe, "report.pdf");
        renamed.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await renamed.ErrorCodeAsync()).ShouldBe("File.UnsupportedType");

        (await FilesScenario.PostResourceFile(owner, projectId, FilesScenario.Pdf, "setup.exe")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await FilesScenario.PostResourceFile(owner, projectId, [], "empty.pdf")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var tooBig = new byte[FileLimits.MaxFileBytes + 1];
        FilesScenario.Pdf.CopyTo(tooBig, 0);
        (await FilesScenario.PostResourceFile(owner, projectId, tooBig, "big.pdf")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        (await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/resources/links", new { title = "x", url = "javascript:alert(1)" }))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        factory.Files.Count.ShouldBe(stored);
        (await FilesScenario.Resources(owner, projectId)).Items.ShouldBeEmpty();
    }

    [Fact]
    public async Task Supervisors_read_and_download_but_change_nothing()
    {
        var owner = await factory.CreateUserAsync();
        var supervisor = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner, visibility: "Private");
        var invitationId = await MilestonesScenario.Invite(owner, projectId, supervisor.Email);
        (await supervisor.Client.PostAsync($"/api/v1/supervisor-invitations/{invitationId}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var resourceId = await FilesScenario.UploadResource(owner, projectId, FilesScenario.Pdf, "srs.pdf");
        var taskId = await TasksScenario.Create(owner, projectId, new { title = "Design" });
        await FilesScenario.AttachToTask(owner, taskId, FilesScenario.Png, "screen.png");

        var list = await FilesScenario.Resources(supervisor, projectId);
        list.Items.ShouldHaveSingleItem().File!.DownloadUrl.ShouldStartWith(InMemoryFileStorage.DownloadBase);
        list.CanAdd.ShouldBeFalse();
        list.Items[0].CanEdit.ShouldBeFalse();
        (await FilesScenario.TaskAttachments(supervisor, taskId)).ShouldHaveSingleItem().CanDelete.ShouldBeFalse();

        (await supervisor.Client.PostJsonAsync($"/api/v1/projects/{projectId}/resources/links", new { title = "x", url = "https://example.com" }))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await FilesScenario.PostResourceFile(supervisor, projectId, FilesScenario.Pdf, "notes.pdf")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await supervisor.Client.DeleteAsync($"/api/v1/resources/{resourceId}")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await FilesScenario.PostTaskFile(supervisor, taskId, FilesScenario.Pdf, "review.pdf")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Private_project_files_stay_hidden_and_public_ones_are_members_only()
    {
        var owner = await factory.CreateUserAsync();
        var outsider = await factory.CreateUserAsync();
        var privateId = await _s.CreateProject(owner, visibility: "Private");
        var publicId = await _s.CreateProject(owner);

        var privateResource = await FilesScenario.UploadResource(owner, privateId, FilesScenario.Pdf, "secret.pdf");
        var privateTask = await TasksScenario.Create(owner, privateId, new { title = "Secret" });
        var privateAttachment = await FilesScenario.AttachToTask(owner, privateTask, FilesScenario.Pdf, "secret.pdf");

        // Private: every route answers 404, as if nothing existed
        (await outsider.Client.GetAsync($"/api/v1/projects/{privateId}/resources")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await outsider.Client.GetAsync($"/api/v1/resources/{privateResource}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await outsider.Client.DeleteAsync($"/api/v1/resources/{privateResource}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await outsider.Client.PostJsonAsync($"/api/v1/projects/{privateId}/resources/links", new { title = "x", url = "https://example.com" }))
            .StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await outsider.Client.GetAsync($"/api/v1/tasks/{privateTask}/attachments")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await outsider.Client.DeleteAsync($"/api/v1/tasks/{privateTask}/attachments/{privateAttachment}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await FilesScenario.PostTaskFile(outsider, privateTask, FilesScenario.Pdf, "x.pdf")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        var leaked = await outsider.Client.GetAsync($"/api/v1/resources/{privateResource}");
        (await leaked.Content.ReadAsStringAsync()).ShouldNotContain("secret.pdf");

        // Public: outsiders see that the project exists but not its files
        var publicResource = await FilesScenario.UploadResource(owner, publicId, FilesScenario.Pdf, "plan.pdf");
        var publicTask = await TasksScenario.Create(owner, publicId, new { title = "Plan" });
        (await outsider.Client.GetAsync($"/api/v1/projects/{publicId}/resources")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await outsider.Client.GetAsync($"/api/v1/resources/{publicResource}")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await outsider.Client.PostJsonAsync($"/api/v1/projects/{publicId}/resources/links", new { title = "x", url = "https://example.com" }))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await outsider.Client.GetAsync($"/api/v1/tasks/{publicTask}/attachments")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        // Unknown ids
        (await owner.Client.GetAsync($"/api/v1/resources/{Guid.NewGuid()}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await owner.Client.DeleteAsync($"/api/v1/tasks/{privateTask}/attachments/{Guid.NewGuid()}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Anonymous_callers_get_401()
    {
        var anonymous = factory.CreateClient();
        (await anonymous.GetAsync($"/api/v1/projects/{Guid.NewGuid()}/resources")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync($"/api/v1/resources/{Guid.NewGuid()}")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.PostJsonAsync($"/api/v1/projects/{Guid.NewGuid()}/resources/links", new { title = "x", url = "https://example.com" }))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.PostAsync($"/api/v1/projects/{Guid.NewGuid()}/resources/files", FilesScenario.Form(FilesScenario.Pdf, "a.pdf")))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync($"/api/v1/tasks/{Guid.NewGuid()}/attachments")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.PostAsync($"/api/v1/conversations/{Guid.NewGuid()}/messages/files", FilesScenario.Form(FilesScenario.Pdf, "a.pdf", "files")))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Archived_projects_keep_their_files_readable_but_read_only()
    {
        var owner = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        var resourceId = await FilesScenario.UploadResource(owner, projectId, FilesScenario.Pdf, "final.pdf");
        var taskId = await TasksScenario.Create(owner, projectId, new { title = "Report" });
        var attachmentId = await FilesScenario.AttachToTask(owner, taskId, FilesScenario.Pdf, "report.pdf");

        (await owner.Client.PutJsonAsync($"/api/v1/projects/{projectId}/status", new { status = "Archived" })).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var list = await FilesScenario.Resources(owner, projectId);
        list.Items.ShouldHaveSingleItem().File.ShouldNotBeNull();
        list.CanAdd.ShouldBeFalse();
        list.Items[0].CanEdit.ShouldBeFalse();

        var add = await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/resources/links", new { title = "x", url = "https://example.com" });
        add.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await add.ErrorCodeAsync()).ShouldBe("Task.BoardReadOnly");
        (await owner.Client.DeleteAsync($"/api/v1/resources/{resourceId}")).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await FilesScenario.PostTaskFile(owner, taskId, FilesScenario.Pdf, "late.pdf")).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await owner.Client.DeleteAsync($"/api/v1/tasks/{taskId}/attachments/{attachmentId}")).StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    // ---------- Task attachments ----------

    [Fact]
    public async Task Members_attach_files_to_tasks_and_deleting_the_task_deletes_them()
    {
        var owner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var other = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        await MessagingScenario.JoinProject(owner, projectId, member);
        await MessagingScenario.JoinProject(owner, projectId, other);
        var taskId = await TasksScenario.Create(member, projectId, new { title = "Wireframes" });

        var pngId = await FilesScenario.AttachToTask(member, taskId, FilesScenario.Png, "home.png");
        var pdfId = await FilesScenario.AttachToTask(other, taskId, FilesScenario.Pdf, "spec.pdf");

        var attachments = await FilesScenario.TaskAttachments(member, taskId);
        attachments.Select(a => a.Id).ShouldBe([pdfId, pngId]);
        var png = attachments.Single(a => a.Id == pngId);
        png.File.ContentType.ShouldBe("image/png");
        png.UploadedBy.UserId.ShouldBe(member.Id);
        png.CanDelete.ShouldBeTrue();
        attachments.Single(a => a.Id == pdfId).CanDelete.ShouldBeFalse();
        (await TasksScenario.Get(member, taskId)).AttachmentCount.ShouldBe(2);
        (await TasksScenario.List(member, projectId)).Items.Single(t => t.Id == taskId).AttachmentCount.ShouldBe(2);
        (await FilesScenario.Resources(owner, projectId)).UsedBytes.ShouldBe(FilesScenario.Png.Length + FilesScenario.Pdf.Length);

        var denied = await member.Client.DeleteAsync($"/api/v1/tasks/{taskId}/attachments/{pdfId}");
        denied.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await denied.ErrorCodeAsync()).ShouldBe("Attachment.CannotDelete");

        var pdfKey = InMemoryFileStorage.KeyOf(attachments.Single(a => a.Id == pdfId).File.DownloadUrl);
        (await owner.Client.DeleteAsync($"/api/v1/tasks/{taskId}/attachments/{pdfId}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        factory.Files.Exists(pdfKey).ShouldBeFalse();

        var pngKey = InMemoryFileStorage.KeyOf(png.File.DownloadUrl);
        (await member.Client.DeleteAsync($"/api/v1/tasks/{taskId}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        factory.Files.Exists(pngKey).ShouldBeFalse();
        (await FilesScenario.Resources(owner, projectId)).UsedBytes.ShouldBe(0);
    }

    // ---------- Message attachments ----------

    [Fact]
    public async Task Messages_carry_files_that_only_participants_can_reach()
    {
        var ali = await factory.CreateUserAsync();
        var mona = await factory.CreateUserAsync();
        var outsider = await factory.CreateUserAsync();
        var dm = await MessagingScenario.StartDm(ali, mona);

        var response = await ali.Client.PostAsync($"/api/v1/conversations/{dm}/messages/files",
            FilesScenario.Form([(FilesScenario.Pdf, "notes.pdf"), (FilesScenario.Png, "shot.png")], "files"));
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var sent = await response.ReadAsync<MessageResponse>();
        sent.Content.ShouldBe(string.Empty);
        sent.Attachments!.Select(a => a.File.FileName).ShouldBe(["notes.pdf", "shot.png"]);

        var page = await MessagingScenario.Messages(mona, dm);
        var received = page.Items.Single(m => m.Id == sent.Id);
        received.Attachments!.Count.ShouldBe(2);
        var keys = received.Attachments.Select(a => InMemoryFileStorage.KeyOf(a.File.DownloadUrl)).ToList();
        keys.ShouldAllBe(k => k.StartsWith($"raw:conversations/{dm}/"));
        factory.Files.Read(keys[0]).ShouldBe(FilesScenario.Pdf);

        // Text-only messages come back with an empty list
        var text = await MessagingScenario.Post(mona, dm, "thanks");
        text.Attachments.ShouldNotBeNull().ShouldBeEmpty();

        (await outsider.Client.GetAsync($"/api/v1/conversations/{dm}/messages")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await outsider.Client.PostAsync($"/api/v1/conversations/{dm}/messages/files", FilesScenario.Form(FilesScenario.Pdf, "x.pdf", "files")))
            .StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // Deleting the message deletes its files
        (await ali.Client.DeleteAsync($"/api/v1/conversations/{dm}/messages/{sent.Id}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        keys.ShouldAllBe(k => !factory.Files.Exists(k));
        (await MessagingScenario.Messages(mona, dm)).Items.Single(m => m.Id == sent.Id).Attachments.ShouldNotBeNull().ShouldBeEmpty();
    }

    [Fact]
    public async Task Message_files_are_checked_like_any_other()
    {
        var ali = await factory.CreateUserAsync();
        var mona = await factory.CreateUserAsync();
        var dm = await MessagingScenario.StartDm(ali, mona);
        var stored = factory.Files.Count;

        var tooMany = Enumerable.Range(0, 6).Select(i => (FilesScenario.Pdf, $"f{i}.pdf")).ToArray();
        (await ali.Client.PostAsync($"/api/v1/conversations/{dm}/messages/files", FilesScenario.Form(tooMany, "files")))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var none = new MultipartFormDataContent { { new StringContent("hi"), "content" } };
        (await ali.Client.PostAsync($"/api/v1/conversations/{dm}/messages/files", none)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var mixed = await ali.Client.PostAsync($"/api/v1/conversations/{dm}/messages/files",
            FilesScenario.Form([(FilesScenario.Pdf, "ok.pdf"), (FilesScenario.Exe, "bad.docx")], "files"));
        mixed.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await mixed.ErrorCodeAsync()).ShouldBe("File.UnsupportedType");

        factory.Files.Count.ShouldBe(stored);
        (await MessagingScenario.Messages(mona, dm)).Items.ShouldBeEmpty();
    }

    [Fact]
    public async Task Channel_files_count_toward_the_project_and_go_when_it_is_deleted()
    {
        var owner = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        var general = (await MessagingScenario.Channels(owner, projectId)).Single(c => c.IsGeneral).Id;

        var message = await (await owner.Client.PostAsync($"/api/v1/conversations/{general}/messages/files",
            FilesScenario.Form(FilesScenario.Pdf, "minutes.pdf", "files", content: "Meeting minutes"))).ReadAsync<MessageResponse>();
        message.Content.ShouldBe("Meeting minutes");
        var resourceId = await FilesScenario.UploadResource(owner, projectId, FilesScenario.Png, "logo.png");
        var taskId = await TasksScenario.Create(owner, projectId, new { title = "Logo" });
        await FilesScenario.AttachToTask(owner, taskId, FilesScenario.Pdf, "brief.pdf");

        (await FilesScenario.Resources(owner, projectId)).UsedBytes.ShouldBe(2 * FilesScenario.Pdf.Length + FilesScenario.Png.Length);

        var keys = new List<string>
        {
            InMemoryFileStorage.KeyOf(message.Attachments!.Single().File.DownloadUrl),
            InMemoryFileStorage.KeyOf((await FilesScenario.Resource(owner, resourceId)).File!.DownloadUrl),
            InMemoryFileStorage.KeyOf((await FilesScenario.TaskAttachments(owner, taskId)).Single().File.DownloadUrl)
        };
        keys.ShouldAllBe(k => factory.Files.Exists(k));

        (await owner.Client.DeleteAsync($"/api/v1/projects/{projectId}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        keys.ShouldAllBe(k => !factory.Files.Exists(k));
        // The archived channel keeps the message, without its file
        (await MessagingScenario.Messages(owner, general)).Items.Single(m => m.Id == message.Id).Attachments.ShouldNotBeNull().ShouldBeEmpty();
    }
}

internal static class FilesScenario
{
    private sealed record IdResponse(Guid Id);

    public static readonly byte[] Pdf = "%PDF-1.7\n1 0 obj\n<<>>\nendobj\n%%EOF"u8.ToArray();
    public static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52];
    public static readonly byte[] Exe = [0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00, 0x00, 0x00, 0x04, 0x00];

    public static MultipartFormDataContent Form(byte[] bytes, string fileName, string field = "file", string? content = null) =>
        Form([(bytes, fileName)], field, content);

    public static MultipartFormDataContent Form((byte[] Bytes, string FileName)[] files, string field, string? content = null)
    {
        var form = new MultipartFormDataContent();
        foreach (var (bytes, fileName) in files)
        {
            var part = new ByteArrayContent(bytes);
            part.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            form.Add(part, field, fileName);
        }

        if (content is not null)
            form.Add(new StringContent(content), "content");
        return form;
    }

    public static async Task<Guid> AddLink(TestAccount user, Guid projectId, object body)
    {
        var response = await user.Client.PostJsonAsync($"/api/v1/projects/{projectId}/resources/links", body);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.ReadAsync<IdResponse>()).Id;
    }

    public static Task<HttpResponseMessage> PostResourceFile(
        TestAccount user, Guid projectId, byte[] bytes, string fileName, string? title = null, string? description = null)
    {
        var form = Form(bytes, fileName);
        if (title is not null)
            form.Add(new StringContent(title), "title");
        if (description is not null)
            form.Add(new StringContent(description), "description");
        return user.Client.PostAsync($"/api/v1/projects/{projectId}/resources/files", form);
    }

    public static async Task<Guid> UploadResource(
        TestAccount user, Guid projectId, byte[] bytes, string fileName, string? title = null, string? description = null)
    {
        var response = await PostResourceFile(user, projectId, bytes, fileName, title, description);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.ReadAsync<IdResponse>()).Id;
    }

    public static async Task<ProjectResourcesResponse> Resources(TestAccount user, Guid projectId) =>
        await (await user.Client.GetAsync($"/api/v1/projects/{projectId}/resources")).ReadAsync<ProjectResourcesResponse>();

    public static async Task<ProjectResourceResponse> Resource(TestAccount user, Guid resourceId) =>
        await (await user.Client.GetAsync($"/api/v1/resources/{resourceId}")).ReadAsync<ProjectResourceResponse>();

    public static Task<HttpResponseMessage> PostTaskFile(TestAccount user, Guid taskId, byte[] bytes, string fileName) =>
        user.Client.PostAsync($"/api/v1/tasks/{taskId}/attachments", Form(bytes, fileName));

    public static async Task<Guid> AttachToTask(TestAccount user, Guid taskId, byte[] bytes, string fileName)
    {
        var response = await PostTaskFile(user, taskId, bytes, fileName);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.ReadAsync<IdResponse>()).Id;
    }

    public static async Task<List<TaskAttachmentResponse>> TaskAttachments(TestAccount user, Guid taskId) =>
        await (await user.Client.GetAsync($"/api/v1/tasks/{taskId}/attachments")).ReadAsync<List<TaskAttachmentResponse>>();
}
