using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Endorsements;
using Freeqy.Domain.Catalog;
using Freeqy.Domain.Users;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Users;

public sealed record TrackSummary(Guid Id, string Name);

/// <param name="Status">Pending skills are only listed on the owner's own profile.</param>
public sealed record SkillSummary(Guid Id, string Name, SkillStatus Status);

public sealed record EducationResponse(
    Guid Id, string Institution, string? Degree, string? FieldOfStudy,
    DateOnly? StartDate, DateOnly? EndDate, string? Grade, string? Description);

public sealed record CertificateResponse(
    Guid Id, string Name, string? Issuer, DateOnly? IssueDate, DateOnly? ExpirationDate,
    string? CredentialId, string? CredentialUrl);

public sealed record SocialLinkResponse(SocialPlatform Platform, string Url);

/// <summary>
/// What anyone can see. Never contains the email or phone number. <paramref name="EndorsementCount"/>: the endorsements
/// the public portfolio shows (0 when the portfolio is private).
/// </summary>
public sealed record PublicProfileResponse(
    Guid Id,
    string UserName,
    string FirstName,
    string LastName,
    string? PhotoUrl,
    string? BannerPhotoUrl,
    string? Summary,
    UserAvailability Availability,
    TrackSummary? Track,
    bool IsStudent,
    string? University,
    string? Faculty,
    int? GraduationYear,
    IReadOnlyList<SkillSummary> Skills,
    IReadOnlyList<EducationResponse> Education,
    IReadOnlyList<CertificateResponse> Certificates,
    IReadOnlyList<SocialLinkResponse> SocialLinks,
    DateTime MemberSince,
    int EndorsementCount = 0);

/// <summary>Private account data, only returned to the owner.</summary>
public sealed record AccountResponse(string Email, bool EmailConfirmed, string? PhoneNumber, IReadOnlyList<string> Roles);

/// <summary>
/// The caller's own profile. <paramref name="MustAcceptTerms"/>: a current Terms or Privacy version exists that they haven't
/// accepted (the client asks them; the API isn't locked). <paramref name="DeletionScheduledFor"/>: when their requested
/// account deletion runs (null when none is pending). Never part of public profiles.
/// </summary>
public sealed record MyProfileResponse(
    PublicProfileResponse Profile,
    AccountResponse Account,
    bool MustAcceptTerms = false,
    DateTime? DeletionScheduledFor = null);

/// <summary>One row in user search results.</summary>
public sealed record UserSummaryResponse(
    Guid Id,
    string UserName,
    string FirstName,
    string LastName,
    string? PhotoUrl,
    string? TrackName,
    UserAvailability Availability,
    string? University);

internal static class ProfileReader
{
    /// <summary>Builds the profile of an already loaded user (with Education, Certificates and SocialLinks).</summary>
    public static async Task<PublicProfileResponse> BuildAsync(
        IApplicationDbContext db, User user, bool includePendingSkills, CancellationToken cancellationToken)
    {
        var skills = await db.UserSkills
            .Where(us => us.UserId == user.Id)
            .Join(db.Skills, us => us.SkillId, s => s.Id, (_, s) => s)
            .Where(s => includePendingSkills || s.Status == SkillStatus.Approved)
            .OrderBy(s => s.Name)
            .Select(s => new SkillSummary(s.Id, s.Name, s.Status))
            .ToListAsync(cancellationToken);

        var track = user.TrackId is null
            ? null
            : await db.Tracks
                .Where(t => t.Id == user.TrackId)
                .Select(t => new TrackSummary(t.Id, t.Name))
                .FirstOrDefaultAsync(cancellationToken);

        var endorsementCount = user.IsPortfolioPrivate
            ? 0
            : await EndorsementQueries.PubliclyShown(db).CountAsync(e => e.EndorsedUserId == user.Id, cancellationToken);

        return new PublicProfileResponse(
            user.Id,
            user.UserName!,
            user.FirstName,
            user.LastName,
            user.PhotoUrl,
            user.BannerPhotoUrl,
            user.Summary,
            user.Availability,
            track,
            user.IsStudent,
            user.University,
            user.Faculty,
            user.GraduationYear,
            skills,
            user.Education
                .OrderByDescending(e => e.StartDate)
                .Select(e => new EducationResponse(e.Id, e.Institution, e.Degree, e.FieldOfStudy, e.StartDate, e.EndDate, e.Grade, e.Description))
                .ToList(),
            user.Certificates
                .OrderByDescending(c => c.IssueDate)
                .Select(c => new CertificateResponse(c.Id, c.Name, c.Issuer, c.IssueDate, c.ExpirationDate, c.CredentialId, c.CredentialUrl))
                .ToList(),
            user.SocialLinks
                .OrderBy(l => l.Platform)
                .Select(l => new SocialLinkResponse(l.Platform, l.Url))
                .ToList(),
            user.CreatedAt,
            endorsementCount);
    }

    public static IQueryable<User> WithProfileSections(this IQueryable<User> users) =>
        users
            .Include(u => u.Education)
            .Include(u => u.Certificates)
            .Include(u => u.SocialLinks);
}
