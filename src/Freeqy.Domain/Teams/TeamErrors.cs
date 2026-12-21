using Freeqy.Domain.Common;

namespace Freeqy.Domain.Teams;

public static class TeamErrors
{
    public static readonly Error NotFound = Error.NotFound("Team.NotFound", "Team not found.");
    public static readonly Error DuplicateName = Error.Conflict("Team.DuplicateName", "A team with this name already exists.");
    public static readonly Error NotAllowed = Error.Forbidden("Team.NotAllowed", "You don't have permission to do this in this team.");
    public static readonly Error MemberNotFound = Error.NotFound("Team.MemberNotFound", "This user isn't a member of the team.");
    public static readonly Error AlreadyMember = Error.Conflict("Team.AlreadyMember", "This user is already a member of the team.");
    public static readonly Error AlreadyInvited = Error.Conflict("Team.AlreadyInvited", "This user already has a pending invitation to the team.");
    public static readonly Error InvitationNotFound = Error.NotFound("Team.InvitationNotFound", "Invitation not found.");
    public static readonly Error InvitationNotPending = Error.Conflict("Team.InvitationNotPending", "This invitation was already answered, cancelled or has expired.");
    public static readonly Error OwnerCannotLeave = Error.Conflict("Team.OwnerCannotLeave", "The owner can't leave the team. Transfer ownership or delete the team.");
    public static readonly Error CannotChangeOwnerRole = Error.Validation("Team.CannotChangeOwnerRole", "Use ownership transfer to change the owner.");
    public static readonly Error InvalidRole = Error.Validation("Team.InvalidRole", "Members can only be made Admin or Member.");
    public static readonly Error TeamFull = Error.Conflict("Team.Full", $"A team can have at most {Team.MaxMembers} members.");
    public static readonly Error TooManyMemberships = Error.Conflict("Team.TooManyMemberships", $"A user can be in at most {Team.MaxMembershipsPerUser} teams.");
    public static readonly Error TooManyOwnedTeams = Error.Conflict("Team.TooManyOwnedTeams", $"A user can own at most {Team.MaxOwnedTeamsPerUser} teams.");
    public static readonly Error Suspended = Error.Conflict("Team.Suspended", "The team was suspended by an admin and is read-only.");
    public static readonly Error HasProjects = Error.Conflict("Team.HasProjects", "The team still owns projects. Delete them or move them first.");
    public static readonly Error InviteeNotFound = Error.NotFound("Team.InviteeNotFound", "The user to invite wasn't found.");
}
