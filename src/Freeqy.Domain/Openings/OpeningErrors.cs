using Freeqy.Domain.Common;

namespace Freeqy.Domain.Openings;

public static class OpeningErrors
{
    public static readonly Error NotFound = Error.NotFound("Opening.NotFound", "Opening not found.");
    public static readonly Error NotAllowed = Error.Forbidden("Opening.NotAllowed", "You don't have permission to manage this opening.");
    public static readonly Error NotOpen = Error.Conflict("Opening.NotOpen", "This opening isn't taking requests.");
    public static readonly Error AlreadyClosed = Error.Conflict("Opening.AlreadyClosed", "The opening is already closed.");
    public static readonly Error NotClosed = Error.Conflict("Opening.NotClosed", "Only a closed opening can be reopened.");
    public static readonly Error Expired = Error.Conflict("Opening.Expired", "The closing date has passed. Set a new one before reopening.");
    public static readonly Error ClosesInPast = Error.Validation("Opening.ClosesInPast", "The closing date must be in the future.");
    public static readonly Error SkillNotFound = Error.Validation("Opening.SkillNotFound", "One or more skills don't exist, aren't approved or aren't active.");
    public static readonly Error TooManyActive = Error.Conflict("Opening.TooManyActive", $"A project or team can have at most {Opening.MaxActivePerHost} open or filled openings.");
    public static readonly Error AlreadyMember = Error.Conflict("Opening.AlreadyMember", "You are already a member here.");
    public static readonly Error AlreadyApplied = Error.Conflict("Opening.AlreadyApplied", "You already have a pending request for this opening.");
    public static readonly Error RequestNotFound = Error.NotFound("JoinRequest.NotFound", "Join request not found.");
    public static readonly Error RequestNotPending = Error.Conflict("JoinRequest.NotPending", "This request was already answered or withdrawn.");

    public static Error SeatsBelowFilled(int filled) =>
        Error.Conflict("Opening.SeatsBelowFilled", $"{filled} seats are already filled; seats can't go below that.");
}
