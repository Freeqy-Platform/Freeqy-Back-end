namespace Freeqy.Domain.Users;

/// <summary>
/// Platform-wide roles (not project or team roles).
/// </summary>
public static class Roles
{
    public const string Admin = "Admin";
    public const string User = "User";

    public static readonly IReadOnlyList<string> All = [Admin, User];
}

public enum UserAvailability
{
    Available = 1,
    Busy = 2,
    NotLookingForProjects = 3
}
