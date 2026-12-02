using Freeqy.Domain.Common;

namespace Freeqy.Domain.Users;

/// <summary>A skill on a user's profile. The skill itself lives in the catalog.</summary>
public sealed class UserSkill
{
    private UserSkill() { }

    internal UserSkill(Guid userId, Guid skillId)
    {
        UserId = userId;
        SkillId = skillId;
    }

    public Guid UserId { get; private set; }
    public Guid SkillId { get; private set; }

    public static UserSkill Create(Guid userId, Guid skillId) => new(userId, skillId);
}

public sealed record EducationDetails(
    string Institution,
    string? Degree,
    string? FieldOfStudy,
    DateOnly? StartDate,
    DateOnly? EndDate,
    string? Grade,
    string? Description);

public sealed class Education : Entity
{
    private Education() { }

    public Guid UserId { get; private set; }
    public string Institution { get; private set; } = string.Empty;
    public string? Degree { get; private set; }
    public string? FieldOfStudy { get; private set; }
    public DateOnly? StartDate { get; private set; }
    public DateOnly? EndDate { get; private set; }
    public string? Grade { get; private set; }
    public string? Description { get; private set; }

    internal static Education Create(Guid userId, EducationDetails details) =>
        new()
        {
            UserId = userId,
            Institution = details.Institution.Trim(),
            Degree = details.Degree?.Trim(),
            FieldOfStudy = details.FieldOfStudy?.Trim(),
            StartDate = details.StartDate,
            EndDate = details.EndDate,
            Grade = details.Grade?.Trim(),
            Description = details.Description?.Trim()
        };
}

public sealed record CertificateDetails(
    string Name,
    string? Issuer,
    DateOnly? IssueDate,
    DateOnly? ExpirationDate,
    string? CredentialId,
    string? CredentialUrl);

public sealed class Certificate : Entity
{
    private Certificate() { }

    public Guid UserId { get; private set; }
    public string Name { get; private set; } = string.Empty;
    public string? Issuer { get; private set; }
    public DateOnly? IssueDate { get; private set; }
    public DateOnly? ExpirationDate { get; private set; }
    public string? CredentialId { get; private set; }
    public string? CredentialUrl { get; private set; }

    internal static Certificate Create(Guid userId, CertificateDetails details) =>
        new()
        {
            UserId = userId,
            Name = details.Name.Trim(),
            Issuer = details.Issuer?.Trim(),
            IssueDate = details.IssueDate,
            ExpirationDate = details.ExpirationDate,
            CredentialId = details.CredentialId?.Trim(),
            CredentialUrl = details.CredentialUrl?.Trim()
        };
}

public enum SocialPlatform
{
    GitHub = 1,
    LinkedIn = 2,
    Behance = 3,
    Dribbble = 4,
    X = 5,
    Facebook = 6,
    YouTube = 7,
    StackOverflow = 8,
    Website = 9
}

public sealed class SocialLink : Entity
{
    private SocialLink() { }

    public Guid UserId { get; private set; }
    public SocialPlatform Platform { get; private set; }
    public string Url { get; private set; } = string.Empty;

    internal static SocialLink Create(Guid userId, SocialPlatform platform, string url) =>
        new() { UserId = userId, Platform = platform, Url = url.Trim() };
}

/// <summary>Which of the two profile images an upload is for.</summary>
public enum ProfileImageKind
{
    Photo = 1,
    Banner = 2
}
