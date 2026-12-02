namespace Freeqy.Domain.Common;

/// <summary>Where an invitation (to a team or a project) stands.</summary>
public enum InvitationStatus
{
    Pending = 1,
    Accepted = 2,
    Declined = 3,
    Cancelled = 4
}
