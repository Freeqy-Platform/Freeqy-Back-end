using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Application.Features.Account;
using Freeqy.Application.Features.Teams;
using Freeqy.Domain.Common;
using Freeqy.Domain.Milestones;
using Freeqy.Domain.Projects;

namespace Freeqy.Application.Features.Projects;

// ---------- Create ----------

/// <summary>
/// Creates a project owned by the caller, or, with <paramref name="TeamId"/>, by a team the caller manages
/// (Owner/Admin), in which case the caller joins as Lead. New projects start in Planning.
/// </summary>
public sealed record CreateProjectCommand(
    string Name,
    string? Description,
    ProjectVisibility Visibility,
    Guid CategoryId,
    IReadOnlyCollection<Guid>? TechnologyIds,
    DateOnly? StartDate = null,
    DateOnly? EndDate = null,
    Guid? TeamId = null,
    ProjectType Type = ProjectType.Personal) : ICommand<Guid>
{
    public ProjectDetails ToDetails() =>
        new(Name, Description, Visibility, CategoryId, TechnologyIds ?? [], StartDate, EndDate, Type);
}

internal sealed class CreateProjectCommandValidator : AbstractValidator<CreateProjectCommand>
{
    public CreateProjectCommandValidator() => this.ProjectDetails(x => x.ToDetails());
}

public sealed class CreateProjectCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<CreateProjectCommand, Guid>
{
    public async ValueTask<Result<Guid>> Handle(CreateProjectCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var details = command.ToDetails();

        Project project;
        if (command.TeamId is { } teamId)
        {
            var team = await db.LoadTeamAsync(teamId, cancellationToken);
            if (team is null || !team.IsVisibleTo(userId))
                return ProjectErrors.TeamNotFound;

            var created = Project.CreateForTeam(details, team, userId, now);
            if (created.IsFailure)
                return created.Error;

            if (await db.OwnedProjectCountAsync(ProjectOwnerType.Team, teamId, cancellationToken) >= Project.MaxOwnedProjects)
                return ProjectErrors.TooManyOwnedProjects;

            project = created.Value;
        }
        else
        {
            if (await db.IsDeletionPendingAsync(userId, cancellationToken))
                return Freeqy.Domain.Users.UserErrors.DeletionPending;

            if (await db.OwnedProjectCountAsync(ProjectOwnerType.User, userId, cancellationToken) >= Project.MaxOwnedProjects)
                return ProjectErrors.TooManyOwnedProjects;

            project = Project.CreateForUser(details, userId, now);
        }

        if (await db.CheckCatalogAsync(details, existing: null, cancellationToken) is { } catalogError)
            return catalogError;

        db.Projects.Add(project);

        // A graduation project starts with the template milestones (Proposal ... Defense), without dates
        if (project.Type == ProjectType.Graduation)
            db.Milestones.AddRange(Milestone.ForGraduation(project.Id));

        await db.SaveChangesAsync(cancellationToken);

        return project.Id;
    }
}

// ---------- Update ----------

/// <summary>Owner or Lead: replaces the editable details (name, description, visibility, category, technologies, dates).</summary>
public sealed record UpdateProjectCommand(
    Guid ProjectId,
    string Name,
    string? Description,
    ProjectVisibility Visibility,
    Guid CategoryId,
    IReadOnlyCollection<Guid>? TechnologyIds,
    DateOnly? StartDate = null,
    DateOnly? EndDate = null,
    ProjectType? Type = null) : ICommand
{
    /// <summary><see cref="Type"/> null keeps <paramref name="current"/>. Switching to Graduation doesn't add the template.</summary>
    public ProjectDetails ToDetails(ProjectType current = ProjectType.Personal) =>
        new(Name, Description, Visibility, CategoryId, TechnologyIds ?? [], StartDate, EndDate, Type ?? current);
}

internal sealed class UpdateProjectCommandValidator : AbstractValidator<UpdateProjectCommand>
{
    public UpdateProjectCommandValidator() => this.ProjectDetails(x => x.ToDetails());
}

public sealed class UpdateProjectCommandHandler(IApplicationDbContext db, ICurrentUser currentUser) : ICommandHandler<UpdateProjectCommand>
{
    public async ValueTask<Result> Handle(UpdateProjectCommand command, CancellationToken cancellationToken)
    {
        var access = await db.LoadProjectAsync(command.ProjectId, currentUser.Id!.Value, cancellationToken);
        if (access is null)
            return ProjectErrors.NotFound;

        if (!access.Actor.CanManage)
            return ProjectErrors.NotAllowed.HideFrom(access);

        var details = command.ToDetails(access.Project.Type);
        if (await db.CheckCatalogAsync(details, access.Project, cancellationToken) is { } catalogError)
            return catalogError;

        var updated = access.Project.Update(access.Actor, details);
        if (updated.IsFailure)
            return updated.Error;

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

// ---------- Status ----------

/// <summary>Owner or Lead: Planning, Active, Completed or Archived (archived projects take no new members).</summary>
public sealed record ChangeProjectStatusCommand(Guid ProjectId, ProjectStatus Status) : ICommand;

internal sealed class ChangeProjectStatusCommandValidator : AbstractValidator<ChangeProjectStatusCommand>
{
    public ChangeProjectStatusCommandValidator() => RuleFor(x => x.Status).IsInEnum();
}

public sealed class ChangeProjectStatusCommandHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : ICommandHandler<ChangeProjectStatusCommand>
{
    public async ValueTask<Result> Handle(ChangeProjectStatusCommand command, CancellationToken cancellationToken)
    {
        var access = await db.LoadProjectAsync(command.ProjectId, currentUser.Id!.Value, cancellationToken);
        if (access is null)
            return ProjectErrors.NotFound;

        var changed = access.Project.ChangeStatus(access.Actor, command.Status);
        if (changed.IsFailure)
            return changed.Error.HideFrom(access);

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

// ---------- Delete ----------

/// <summary>Owner only (for team projects: the team's Owner or Admins). Soft delete with no restore.</summary>
public sealed record DeleteProjectCommand(Guid ProjectId) : ICommand;

public sealed class DeleteProjectCommandHandler(IApplicationDbContext db, ICurrentUser currentUser) : ICommandHandler<DeleteProjectCommand>
{
    public async ValueTask<Result> Handle(DeleteProjectCommand command, CancellationToken cancellationToken)
    {
        var access = await db.LoadProjectAsync(command.ProjectId, currentUser.Id!.Value, cancellationToken, invitations: _ => true);
        if (access is null)
            return ProjectErrors.NotFound;

        var allowed = access.Project.Delete(access.Actor);
        if (allowed.IsFailure)
            return allowed.Error.HideFrom(access);

        // Children are loaded, so EF deletes them with the project (which itself is only marked deleted)
        db.Projects.Remove(access.Project);
        await db.SaveChangesAsync(cancellationToken);

        return Result.Success();
    }
}

// ---------- Move to a team ----------

/// <summary>
/// The owning user moves their project to a team where they are Owner or Admin. They stay in the project as Lead.
/// </summary>
public sealed record MoveProjectToTeamCommand(Guid ProjectId, Guid TeamId) : ICommand;

internal sealed class MoveProjectToTeamCommandValidator : AbstractValidator<MoveProjectToTeamCommand>
{
    public MoveProjectToTeamCommandValidator() => RuleFor(x => x.TeamId).NotEmpty();
}

public sealed class MoveProjectToTeamCommandHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : ICommandHandler<MoveProjectToTeamCommand>
{
    public async ValueTask<Result> Handle(MoveProjectToTeamCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var access = await db.LoadProjectAsync(command.ProjectId, userId, cancellationToken);
        if (access is null)
            return ProjectErrors.NotFound;

        if (!access.Actor.IsOwner)
            return ProjectErrors.NotAllowed.HideFrom(access);

        var team = await db.LoadTeamAsync(command.TeamId, cancellationToken);
        if (team is null || !team.IsVisibleTo(userId))
            return ProjectErrors.TeamNotFound;

        var moved = access.Project.MoveToTeam(access.Actor, team);
        if (moved.IsFailure)
            return moved.Error;

        if (await db.OwnedProjectCountAsync(ProjectOwnerType.Team, team.Id, cancellationToken) >= Project.MaxOwnedProjects)
            return ProjectErrors.TooManyOwnedProjects;

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}
