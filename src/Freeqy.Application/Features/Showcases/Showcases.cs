using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Application.Abstractions.Storage;
using Freeqy.Application.Features.Files;
using Freeqy.Application.Features.Portfolios;
using Freeqy.Application.Features.Projects;
using Freeqy.Application.Features.Users;
using Freeqy.Domain.Common;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Showcases;
using Freeqy.Domain.Teams;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Freeqy.Application.Features.Showcases;

public sealed record ShowcaseLinkResponse(string Label, string Url);

/// <param name="IsCover">Exactly one image is the cover while there are any.</param>
public sealed record ShowcaseImageResponse(Guid Id, string Url, string? Caption, int Position, bool IsCover);

/// <summary>A current or former member. <paramref name="Role"/> is the current one, or the last one for former members.</summary>
public sealed record ShowcaseMemberResponse(
    Guid UserId,
    string UserName,
    string FirstName,
    string LastName,
    string? PhotoUrl,
    ProjectRole Role,
    bool IsCurrentMember,
    ContributionResponse Contribution);

public sealed record ShowcaseSupervisorResponse(Guid UserId, string UserName, string FirstName, string LastName, string? PhotoUrl);

/// <summary>
/// A project's showcase page. Never contains an email or phone number. <paramref name="Team"/> is set only for a public
/// owning team. Members with a private portfolio, a blocked account, or who hid the project from their portfolio are
/// left out.
/// </summary>
public sealed record ShowcaseResponse(
    Guid ProjectId,
    string ProjectName,
    string? ProjectDescription,
    ProjectStatus Status,
    ProjectType Type,
    string? Category,
    DateOnly? StartDate,
    DateOnly? EndDate,
    PortfolioTeamResponse? Team,
    IReadOnlyList<PortfolioTechnologyRefResponse> Technologies,
    string? Summary,
    string? Body,
    string? DemoUrl,
    string? RepoUrl,
    IReadOnlyList<ShowcaseLinkResponse> Links,
    IReadOnlyList<ShowcaseImageResponse> Images,
    string? CoverImageUrl,
    IReadOnlyList<ShowcaseMemberResponse> Members,
    IReadOnlyList<ShowcaseSupervisorResponse> Supervisors,
    DateTime? PublishedAt,
    DateTime? UpdatedAt);

/// <summary>
/// The showcase as the project's members and supervisors see it, live or not. <paramref name="IsLive"/>: the public
/// page shows it (published, and the project is Public and Completed).
/// </summary>
public sealed record ShowcaseDraftResponse(ShowcaseResponse Showcase, bool IsPublished, bool IsLive, bool CanEdit);

// ---------- Read ----------

/// <summary>
/// The public page (no sign-in needed). 404 unless the showcase is published and the project is live, Public and
/// Completed.
/// </summary>
public sealed record GetShowcaseQuery(Guid ProjectId) : IQuery<ShowcaseResponse>;

public sealed class GetShowcaseQueryHandler(IApplicationDbContext db) : IQueryHandler<GetShowcaseQuery, ShowcaseResponse>
{
    public async ValueTask<Result<ShowcaseResponse>> Handle(GetShowcaseQuery query, CancellationToken cancellationToken)
    {
        var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == query.ProjectId, cancellationToken);
        var showcase = await ShowcaseQueries.LoadAsync(db, query.ProjectId, track: false, cancellationToken);
        if (project is null || showcase is null || !ShowcaseRules.IsLive(showcase.IsPublished, project))
            return ShowcaseErrors.NotFound;

        return await ShowcaseReader.BuildAsync(db, project, showcase, cancellationToken);
    }
}

/// <summary>
/// The showcase for the project's members (with the owning team's Owner/Admins) and supervisors, whether or not it is
/// live. Outsiders: public project 403, private 404.
/// </summary>
public sealed record GetShowcaseDraftQuery(Guid ProjectId) : IQuery<ShowcaseDraftResponse>;

public sealed class GetShowcaseDraftQueryHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : IQueryHandler<GetShowcaseDraftQuery, ShowcaseDraftResponse>
{
    public async ValueTask<Result<ShowcaseDraftResponse>> Handle(GetShowcaseDraftQuery query, CancellationToken cancellationToken)
    {
        var access = await db.LoadProjectAsync(query.ProjectId, currentUser.Id!.Value, cancellationToken);
        if (access is null)
            return ProjectErrors.NotFound;

        var (project, _, actor) = access;
        if (actor.Role is null && !actor.IsSupervisor)
            return project.IsVisibleTo(actor) ? ShowcaseErrors.NotAMember : ProjectErrors.NotFound;

        var showcase = await ShowcaseQueries.LoadAsync(db, query.ProjectId, track: false, cancellationToken);
        if (showcase is null)
            return ShowcaseErrors.NotFound;

        var response = await ShowcaseReader.BuildAsync(db, project, showcase, cancellationToken);
        return new ShowcaseDraftResponse(
            response, showcase.IsPublished, ShowcaseRules.IsLive(showcase.IsPublished, project), actor.CanManage);
    }
}

// ---------- Edit ----------

/// <summary>
/// Managers write the showcase text and links (creating the showcase the first time). Null or empty fields are cleared;
/// links replace the current ones. Clearing the summary unpublishes it.
/// </summary>
public sealed record UpdateShowcaseCommand(
    Guid ProjectId, string? Summary, string? Body, string? DemoUrl, string? RepoUrl, IReadOnlyList<ShowcaseLinkInput>? Links) : ICommand;

internal sealed class UpdateShowcaseCommandValidator : AbstractValidator<UpdateShowcaseCommand>
{
    public UpdateShowcaseCommandValidator()
    {
        RuleFor(x => x.ProjectId).NotEmpty();
        RuleFor(x => x.Summary).MaximumLength(ProjectShowcase.SummaryMaxLength);
        RuleFor(x => x.Body).MaximumLength(ProjectShowcase.BodyMaxLength);
        RuleFor(x => x.DemoUrl!).HttpUrl().When(x => !string.IsNullOrWhiteSpace(x.DemoUrl));
        RuleFor(x => x.RepoUrl!).HttpUrl().When(x => !string.IsNullOrWhiteSpace(x.RepoUrl));
        RuleFor(x => x.Links)
            .Must(links => links is null || links.Count <= ProjectShowcase.MaxLinks)
            .WithMessage($"A showcase has at most {ProjectShowcase.MaxLinks} extra links.");
        RuleForEach(x => x.Links).ChildRules(link =>
        {
            link.RuleFor(l => l.Label).NotEmpty().MaximumLength(ProjectShowcase.LinkLabelMaxLength);
            link.RuleFor(l => l.Url).HttpUrl();
        });
    }
}

public sealed class UpdateShowcaseCommandHandler(IApplicationDbContext db, ICurrentUser currentUser) : ICommandHandler<UpdateShowcaseCommand>
{
    public async ValueTask<Result> Handle(UpdateShowcaseCommand command, CancellationToken cancellationToken)
    {
        var edit = await ShowcaseQueries.LoadForEditAsync(db, command.ProjectId, currentUser.Id!.Value, create: true, cancellationToken);
        if (edit.IsFailure)
            return edit.Error;

        edit.Value.Update(new ShowcaseDetails(command.Summary, command.Body, command.DemoUrl, command.RepoUrl, command.Links ?? []));
        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

/// <summary>Publishes (needs a summary) or unpublishes the showcase. It is live only while the project is Public and Completed.</summary>
public sealed record PublishShowcaseCommand(Guid ProjectId, bool Publish) : ICommand;

public sealed class PublishShowcaseCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<PublishShowcaseCommand>
{
    public async ValueTask<Result> Handle(PublishShowcaseCommand command, CancellationToken cancellationToken)
    {
        var edit = await ShowcaseQueries.LoadForEditAsync(db, command.ProjectId, currentUser.Id!.Value, create: false, cancellationToken);
        if (edit.IsFailure)
            return edit.Error;

        if (command.Publish)
        {
            var publish = edit.Value.Publish(timeProvider.GetUtcNow().UtcDateTime);
            if (publish.IsFailure)
                return publish;
        }
        else
        {
            edit.Value.Unpublish();
        }

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

// ---------- Images ----------

/// <summary>
/// Managers add an image (JPEG, PNG or WebP, up to 5 MB; public, resized by the storage). Up to 8; the first one is the
/// cover. Creates the showcase if there is none yet.
/// </summary>
public sealed record UploadShowcaseImageCommand(Guid ProjectId, FileUpload File, string? Caption) : ICommand<Guid>;

internal sealed class UploadShowcaseImageCommandValidator : AbstractValidator<UploadShowcaseImageCommand>
{
    public UploadShowcaseImageCommandValidator()
    {
        RuleFor(x => x.ProjectId).NotEmpty();
        RuleFor(x => x.Caption).MaximumLength(ProjectShowcase.CaptionMaxLength);
        RuleFor(x => x.File.Length)
            .GreaterThan(0).WithMessage("The file is empty.")
            .LessThanOrEqualTo(ImageFiles.MaxBytes).WithMessage($"The image must be {ImageFiles.MaxBytes / 1024 / 1024} MB or smaller.")
            .OverridePropertyName("File");
    }
}

public sealed class UploadShowcaseImageCommandHandler(
    IApplicationDbContext db,
    ICurrentUser currentUser,
    IFileStorage fileStorage,
    TimeProvider timeProvider,
    ILogger<UploadShowcaseImageCommandHandler> logger) : ICommandHandler<UploadShowcaseImageCommand, Guid>
{
    public async ValueTask<Result<Guid>> Handle(UploadShowcaseImageCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var edit = await ShowcaseQueries.LoadForEditAsync(db, command.ProjectId, userId, create: true, cancellationToken);
        if (edit.IsFailure)
            return edit.Error;

        var showcase = edit.Value;
        var canAdd = showcase.CanAddImage();
        if (canAdd.IsFailure)
            return canAdd.Error;

        // The declared content type is only a hint; the bytes decide
        if (!await ImageFiles.HasImageSignatureAsync(command.File.Content, cancellationToken))
            return ShowcaseErrors.UnsupportedImage;

        var stored = await fileStorage.UploadImageAsync(command.File, $"projects/{command.ProjectId}/showcase", cancellationToken);
        var image = showcase.AddImage(stored.Key, stored.Url, command.Caption, userId, timeProvider.GetUtcNow().UtcDateTime);
        if (image.IsFailure)
        {
            await fileStorage.DeleteQuietlyAsync([stored.Key], logger, CancellationToken.None);
            return image.Error;
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            await fileStorage.DeleteQuietlyAsync([stored.Key], logger, CancellationToken.None);
            throw;
        }

        return image.Value.Id;
    }
}

public sealed record UpdateShowcaseImageCommand(Guid ProjectId, Guid ImageId, string? Caption) : ICommand;

internal sealed class UpdateShowcaseImageCommandValidator : AbstractValidator<UpdateShowcaseImageCommand>
{
    public UpdateShowcaseImageCommandValidator() => RuleFor(x => x.Caption).MaximumLength(ProjectShowcase.CaptionMaxLength);
}

public sealed class UpdateShowcaseImageCommandHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : ICommandHandler<UpdateShowcaseImageCommand>
{
    public async ValueTask<Result> Handle(UpdateShowcaseImageCommand command, CancellationToken cancellationToken) =>
        await ShowcaseQueries.EditAsync(db, command.ProjectId, currentUser.Id!.Value, s => s.SetCaption(command.ImageId, command.Caption), cancellationToken);
}

/// <summary>Makes the image the cover (the other images stop being it).</summary>
public sealed record SetShowcaseCoverCommand(Guid ProjectId, Guid ImageId) : ICommand;

public sealed class SetShowcaseCoverCommandHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : ICommandHandler<SetShowcaseCoverCommand>
{
    public async ValueTask<Result> Handle(SetShowcaseCoverCommand command, CancellationToken cancellationToken) =>
        await ShowcaseQueries.EditAsync(db, command.ProjectId, currentUser.Id!.Value, s => s.SetCover(command.ImageId), cancellationToken);
}

/// <summary>The new order: every image of the showcase exactly once.</summary>
public sealed record ReorderShowcaseImagesCommand(Guid ProjectId, IReadOnlyList<Guid> ImageIds) : ICommand;

internal sealed class ReorderShowcaseImagesCommandValidator : AbstractValidator<ReorderShowcaseImagesCommand>
{
    public ReorderShowcaseImagesCommandValidator() => RuleFor(x => x.ImageIds).NotNull();
}

public sealed class ReorderShowcaseImagesCommandHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : ICommandHandler<ReorderShowcaseImagesCommand>
{
    public async ValueTask<Result> Handle(ReorderShowcaseImagesCommand command, CancellationToken cancellationToken) =>
        await ShowcaseQueries.EditAsync(db, command.ProjectId, currentUser.Id!.Value, s => s.Reorder(command.ImageIds), cancellationToken);
}

/// <summary>Removes the image (deleted from storage after saving). A removed cover passes to the first remaining image.</summary>
public sealed record DeleteShowcaseImageCommand(Guid ProjectId, Guid ImageId) : ICommand;

public sealed class DeleteShowcaseImageCommandHandler(
    IApplicationDbContext db,
    ICurrentUser currentUser,
    IFileStorage fileStorage,
    ILogger<DeleteShowcaseImageCommandHandler> logger) : ICommandHandler<DeleteShowcaseImageCommand>
{
    public async ValueTask<Result> Handle(DeleteShowcaseImageCommand command, CancellationToken cancellationToken)
    {
        var edit = await ShowcaseQueries.LoadForEditAsync(db, command.ProjectId, currentUser.Id!.Value, create: false, cancellationToken);
        if (edit.IsFailure)
            return edit.Error == ShowcaseErrors.NotFound ? ShowcaseErrors.ImageNotFound : edit.Error;

        var removed = edit.Value.RemoveImage(command.ImageId);
        if (removed.IsFailure)
            return removed.Error;

        await db.SaveChangesAsync(cancellationToken);
        await fileStorage.DeleteQuietlyAsync([removed.Value], logger, CancellationToken.None);
        return Result.Success();
    }
}

// ---------- Cleanup ----------

/// <summary>
/// Deleting a project deletes its showcase and the showcase's images. Failures are logged: the project is already
/// deleted, and a leftover showcase is unreachable.
/// </summary>
public sealed class ShowcaseCleanupHandler(IApplicationDbContext db, IFileStorage fileStorage, ILogger<ShowcaseCleanupHandler> logger)
    : Mediator.INotificationHandler<ProjectDeleted>
{
    public async ValueTask Handle(ProjectDeleted notification, CancellationToken cancellationToken)
    {
        try
        {
            var showcase = await ShowcaseQueries.LoadAsync(db, notification.ProjectId, track: true, cancellationToken);
            if (showcase is null)
                return;

            var keys = showcase.Images.Select(i => i.StorageKey).ToList();
            db.ProjectShowcases.Remove(showcase);
            await db.SaveChangesAsync(cancellationToken);
            await fileStorage.DeleteQuietlyAsync(keys, logger, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Deleting the showcase of project {ProjectId} failed", notification.ProjectId);
        }
    }
}

// ---------- Shared ----------

internal static class ShowcaseQueries
{
    public static async Task<ProjectShowcase?> LoadAsync(IApplicationDbContext db, Guid projectId, bool track, CancellationToken cancellationToken)
    {
        var query = db.ProjectShowcases.Include(s => s.Images).Include(s => s.Links);
        return await (track ? query : query.AsNoTracking()).FirstOrDefaultAsync(s => s.ProjectId == projectId, cancellationToken);
    }

    /// <summary>
    /// The showcase of a live project the caller manages (Owner/Lead, or the owning team's Owner/Admins). Members,
    /// supervisors and public outsiders get 403, private outsiders 404. <paramref name="create"/> adds an empty one when
    /// there is none; otherwise that's 404.
    /// </summary>
    public static async Task<Result<ProjectShowcase>> LoadForEditAsync(
        IApplicationDbContext db, Guid projectId, Guid userId, bool create, CancellationToken cancellationToken)
    {
        var access = await db.LoadProjectAsync(projectId, userId, cancellationToken);
        if (access is null)
            return ProjectErrors.NotFound;

        var (project, _, actor) = access;
        if (!actor.CanManage)
            return project.IsVisibleTo(actor) ? ShowcaseErrors.NotAllowed : ProjectErrors.NotFound;

        // A suspended project is read-only, its showcase included
        if (project.IsSuspended)
            return ProjectErrors.Suspended;

        var showcase = await LoadAsync(db, projectId, track: true, cancellationToken);
        if (showcase is not null)
            return showcase;
        if (!create)
            return ShowcaseErrors.NotFound;

        showcase = ProjectShowcase.Create(projectId);
        db.ProjectShowcases.Add(showcase);
        return showcase;
    }

    /// <summary>Loads for a manager, applies <paramref name="change"/> and saves when it succeeds.</summary>
    public static async Task<Result> EditAsync(
        IApplicationDbContext db, Guid projectId, Guid userId, Func<ProjectShowcase, Result> change, CancellationToken cancellationToken)
    {
        var edit = await LoadForEditAsync(db, projectId, userId, create: false, cancellationToken);
        if (edit.IsFailure)
            return edit.Error == ShowcaseErrors.NotFound ? ShowcaseErrors.ImageNotFound : edit.Error;

        var result = change(edit.Value);
        if (result.IsFailure)
            return result;

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

internal static class ShowcaseReader
{
    public static async Task<ShowcaseResponse> BuildAsync(
        IApplicationDbContext db, Project project, ProjectShowcase showcase, CancellationToken cancellationToken)
    {
        var category = await db.Categories.AsNoTracking()
            .Where(c => c.Id == project.CategoryId).Select(c => c.Name).FirstOrDefaultAsync(cancellationToken);

        // A private team's name never shows
        var team = project.OwnerTeamId is { } teamId
            ? await db.Teams.AsNoTracking()
                .Where(t => t.Id == teamId && t.Visibility == TeamVisibility.Public && t.SuspendedAt == null)
                .Select(t => new PortfolioTeamResponse(t.Id, t.Name))
                .FirstOrDefaultAsync(cancellationToken)
            : null;

        var technologies = await db.ProjectTechnologies.AsNoTracking()
            .Where(pt => pt.ProjectId == project.Id)
            .Join(db.Technologies, pt => pt.TechnologyId, t => t.Id, (_, t) => new PortfolioTechnologyRefResponse(t.Id, t.Name))
            .ToListAsync(cancellationToken);

        var members = await PortfolioReader.ProjectMembersAsync(db, project.Id, cancellationToken);

        var supervisors = await db.ProjectSupervisors.AsNoTracking()
            .Where(s => s.ProjectId == project.Id)
            .Join(db.Users, s => s.UserId, u => u.Id, (s, u) => new { s.JoinedAt, u })
            .Where(x => x.u.BlockedAt == null && !x.u.IsPortfolioPrivate &&
                        !db.PortfolioHiddenProjects.Any(h => h.UserId == x.u.Id && h.ProjectId == project.Id))
            .OrderBy(x => x.JoinedAt)
            .Select(x => new ShowcaseSupervisorResponse(x.u.Id, x.u.UserName!, x.u.FirstName, x.u.LastName, x.u.PhotoUrl))
            .ToListAsync(cancellationToken);

        var images = showcase.Images.OrderBy(i => i.Position)
            .Select(i => new ShowcaseImageResponse(i.Id, i.Url, i.Caption, i.Position, i.IsCover)).ToList();

        return new ShowcaseResponse(
            project.Id, project.Name, project.Description, project.Status, project.Type, category, project.StartDate, project.EndDate,
            team, technologies, showcase.Summary, showcase.Body, showcase.DemoUrl, showcase.RepoUrl,
            showcase.Links.OrderBy(l => l.Position).Select(l => new ShowcaseLinkResponse(l.Label, l.Url)).ToList(),
            images, showcase.Cover?.Url,
            members.Select(m => new ShowcaseMemberResponse(
                m.UserId, m.UserName, m.FirstName, m.LastName, m.PhotoUrl, m.Role, m.IsCurrentMember, m.Contribution)).ToList(),
            supervisors, showcase.IsPublished ? showcase.PublishedAt : null, showcase.UpdatedAt ?? showcase.CreatedAt);
    }
}
