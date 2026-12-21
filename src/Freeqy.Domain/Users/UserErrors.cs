using Freeqy.Domain.Common;

namespace Freeqy.Domain.Users;

public static class UserErrors
{
    public static readonly Error NotFound = Error.NotFound("User.NotFound", "User not found.");
    public static readonly Error InvalidCredentials = Error.Unauthorized("User.InvalidCredentials", "Invalid email/username or password.");
    public static readonly Error EmailNotConfirmed = Error.Forbidden("User.EmailNotConfirmed", "Please confirm your email before signing in.");
    public static readonly Error LockedOut = Error.Forbidden("User.LockedOut", "Too many failed attempts. Try again later.");
    public static readonly Error Blocked = Error.Forbidden("User.Blocked", "This account has been blocked.");
    public static readonly Error DuplicateEmail = Error.Conflict("User.DuplicateEmail", "An account with this email already exists.");
    public static readonly Error DuplicateUserName = Error.Conflict("User.DuplicateUserName", "This username is already taken.");
    public static readonly Error EmailAlreadyConfirmed = Error.Conflict("User.EmailAlreadyConfirmed", "This email is already confirmed.");
    public static readonly Error InvalidToken = Error.Validation("User.InvalidToken", "The link is invalid or has expired.");
    public static readonly Error InvalidRefreshToken = Error.Unauthorized("User.InvalidRefreshToken", "The refresh token is invalid or has expired.");
    public static readonly Error InvalidExternalLogin = Error.Unauthorized("User.InvalidExternalLogin", "External sign-in failed.");
    public static readonly Error InvalidPassword = Error.Validation("User.InvalidPassword", "The current password is incorrect.");
    public static readonly Error TrackNotFound = Error.Validation("User.TrackNotFound", "The selected track doesn't exist or is no longer available.");
    public static readonly Error SkillsNotUsable = Error.Validation("User.SkillsNotUsable", "One or more skills don't exist or aren't available.");
    public static readonly Error CannotBlockSelf = Error.Validation("User.CannotBlockSelf", "You can't block your own account.");
    public static readonly Error CannotBlockAdmin = Error.Forbidden("User.CannotBlockAdmin", "Admins can't be blocked.");
    public static readonly Error DeletionNotRequested = Error.Conflict("User.DeletionNotRequested", "There is no pending account deletion to cancel.");
    public static readonly Error DeletionPending = Error.Conflict("User.DeletionPending", "This account is scheduled for deletion. Cancel the deletion first to own projects or teams.");
    public static readonly Error OwnsProjectsOrTeams = Error.Conflict("User.OwnsProjectsOrTeams", "Move, hand over or delete the projects and teams you own before deleting your account.");
    public static readonly Error ExportTooSoon = Error.Conflict("User.ExportTooSoon", "You can export your data once an hour.");
    public static readonly Error TermsNotAccepted = Error.Validation("User.TermsNotAccepted", "Accept the terms of use and the privacy policy to create an account.");
    public static readonly Error UnsupportedImage = Error.Validation("User.UnsupportedImage", "Upload a JPEG, PNG or WebP image.");
}
