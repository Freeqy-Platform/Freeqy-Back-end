using Freeqy.Domain.Common;

namespace Freeqy.Domain.Projects;

public static class ProjectErrors
{
    public static readonly Error NotFound = Error.NotFound("Project.NotFound", "Project not found.");
    public static readonly Error NotAllowed = Error.Forbidden("Project.NotAllowed", "You don't have permission to do this in this project.");
    public static readonly Error MemberNotFound = Error.NotFound("Project.MemberNotFound", "This user isn't a member of the project.");
    public static readonly Error AlreadyMember = Error.Conflict("Project.AlreadyMember", "This user is already a member of the project.");
    public static readonly Error AlreadyInvited = Error.Conflict("Project.AlreadyInvited", "This user already has a pending invitation to the project.");
    public static readonly Error InvitationNotFound = Error.NotFound("Project.InvitationNotFound", "Invitation not found.");
    public static readonly Error InvitationNotPending = Error.Conflict("Project.InvitationNotPending", "This invitation was already answered, cancelled or has expired.");
    public static readonly Error InviteeNotFound = Error.NotFound("Project.InviteeNotFound", "The user to invite wasn't found.");
    public static readonly Error OwnerCannotLeave = Error.Conflict("Project.OwnerCannotLeave", "The owner can't leave the project. Move it to a team or delete it.");
    public static readonly Error CannotChangeOwnerRole = Error.Validation("Project.CannotChangeOwnerRole", "The owner's role can't be changed.");
    public static readonly Error InvalidRole = Error.Validation("Project.InvalidRole", "Members can only be made Lead or Member.");
    public static readonly Error ProjectFull = Error.Conflict("Project.Full", $"A project can have at most {Project.MaxMembers} members.");
    public static readonly Error Suspended = Error.Conflict("Project.Suspended", "The project was suspended by an admin and is read-only.");
    public static readonly Error Archived = Error.Conflict("Project.Archived", "The project is archived. Change its status to add members.");
    public static readonly Error TooManyOwnedProjects = Error.Conflict("Project.TooManyOwnedProjects", $"An owner can have at most {Project.MaxOwnedProjects} projects.");
    public static readonly Error AlreadyTeamOwned = Error.Conflict("Project.AlreadyTeamOwned", "The project already belongs to a team.");
    public static readonly Error TeamNotFound = Error.NotFound("Project.TeamNotFound", "Team not found.");
    public static readonly Error NotTeamManager = Error.Forbidden("Project.NotTeamManager", "You must be the Owner or an Admin of the team.");
    public static readonly Error CategoryNotFound = Error.Validation("Project.CategoryNotFound", "The category doesn't exist or isn't active.");
    public static readonly Error AlreadySupervisor = Error.Conflict("Project.AlreadySupervisor", "This person already supervises the project.");
    public static readonly Error SupervisorsFull = Error.Conflict("Project.SupervisorsFull", $"A project can have at most {Project.MaxSupervisors} supervisors (including pending invitations).");
    public static readonly Error SupervisorNotFound = Error.NotFound("Project.SupervisorNotFound", "Supervisor not found.");
    public static readonly Error EmailNotConfirmed = Error.Forbidden("Project.EmailNotConfirmed", "Confirm your email before accepting the invitation.");
    public static readonly Error TechnologyNotFound = Error.Validation("Project.TechnologyNotFound", "One or more technologies don't exist or aren't active.");
}
