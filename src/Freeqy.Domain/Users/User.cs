using Freeqy.Domain.Common;
using Microsoft.AspNetCore.Identity;

namespace Freeqy.Domain.Users;

public sealed record ProfileDetails(
    string FirstName,
    string LastName,
    string? Summary,
    UserAvailability Availability,
    Guid? TrackId,
    bool IsStudent,
    string? University,
    string? Faculty,
    int? GraduationYear);

public sealed class User : IdentityUser<Guid>, IAuditable
{
    public const int MaxSkills = 30;
    public const int MaxEducation = 10;
    public const int MaxCertificates = 30;

    /// <summary>How long a deletion request waits before it runs; the user can cancel in that time.</summary>
    public static readonly TimeSpan DeletionGracePeriod = TimeSpan.FromDays(14);

    public const string DeletedFirstName = "Deleted";
    public const string DeletedLastName = "user";

    private readonly List<RefreshToken> _refreshTokens = [];
    private readonly List<UserSkill> _skills = [];
    private readonly List<Education> _education = [];
    private readonly List<Certificate> _certificates = [];
    private readonly List<SocialLink> _socialLinks = [];

    // For EF Core and Identity
    public User()
    {
        Id = Guid.CreateVersion7();
        SecurityStamp = Guid.NewGuid().ToString();
    }

    public static User Create(string email, string userName, string firstName, string lastName, bool emailConfirmed = false) =>
        new()
        {
            Email = email.Trim(),
            UserName = userName.Trim(),
            FirstName = firstName.Trim(),
            LastName = lastName.Trim(),
            EmailConfirmed = emailConfirmed
        };

    public string FirstName { get; private set; } = string.Empty;
    public string LastName { get; private set; } = string.Empty;
    public string? Summary { get; private set; }
    public UserAvailability Availability { get; private set; } = UserAvailability.Available;
    public Guid? TrackId { get; private set; }

    // Profile images. The storage key is what the file store needs to delete the old file.
    public string? PhotoUrl { get; private set; }
    public string? PhotoStorageKey { get; private set; }
    public string? BannerPhotoUrl { get; private set; }
    public string? BannerStorageKey { get; private set; }

    // Graduation-project context
    public bool IsStudent { get; private set; }
    public string? University { get; private set; }
    public string? Faculty { get; private set; }
    public int? GraduationYear { get; private set; }

    public DateTime? BlockedAt { get; private set; }
    public string? BlockReason { get; private set; }
    public bool IsBlocked => BlockedAt.HasValue;

    /// <summary>When true, the public portfolio returns "not found" to everyone (the owner still reads their own).</summary>
    public bool IsPortfolioPrivate { get; private set; }

    /// <summary>Set when the user asked to delete their account; the deletion runs at <see cref="DeletionScheduledFor"/>.</summary>
    public DateTime? DeletionRequestedAt { get; private set; }

    public DateTime? DeletionScheduledFor { get; private set; }

    /// <summary>
    /// Set once the account was deleted: the row stays as an anonymous "Deleted user" so messages, tasks and activity keep
    /// their author, but every personal detail is gone and nobody can sign in.
    /// </summary>
    public DateTime? AccountDeletedAt { get; private set; }

    public bool IsDeletionPending => DeletionScheduledFor is not null && AccountDeletedAt is null;

    public bool IsDeleted => AccountDeletedAt is not null;

    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }

    public IReadOnlyCollection<RefreshToken> RefreshTokens => _refreshTokens.AsReadOnly();
    public IReadOnlyCollection<UserSkill> Skills => _skills.AsReadOnly();
    public IReadOnlyCollection<Education> Education => _education.AsReadOnly();
    public IReadOnlyCollection<Certificate> Certificates => _certificates.AsReadOnly();
    public IReadOnlyCollection<SocialLink> SocialLinks => _socialLinks.AsReadOnly();

    public string FullName => $"{FirstName} {LastName}".Trim();

    public void UpdateProfile(ProfileDetails details)
    {
        FirstName = details.FirstName.Trim();
        LastName = details.LastName.Trim();
        Summary = NullIfEmpty(details.Summary);
        Availability = details.Availability;
        TrackId = details.TrackId;
        IsStudent = details.IsStudent;
        University = NullIfEmpty(details.University);
        Faculty = NullIfEmpty(details.Faculty);
        GraduationYear = details.GraduationYear;
    }

    /// <summary>Fills empty names from an external provider without overwriting what the user typed.</summary>
    public void FillMissingNames(string? firstName, string? lastName)
    {
        if (string.IsNullOrWhiteSpace(FirstName) && !string.IsNullOrWhiteSpace(firstName))
            FirstName = firstName.Trim();
        if (string.IsNullOrWhiteSpace(LastName) && !string.IsNullOrWhiteSpace(lastName))
            LastName = lastName.Trim();
    }

    /// <summary>Sets the image and returns the storage key of the file it replaces, if any, so the caller can delete it.</summary>
    public string? SetImage(ProfileImageKind kind, string url, string storageKey)
    {
        string? previous;
        if (kind == ProfileImageKind.Photo)
        {
            previous = PhotoStorageKey;
            (PhotoUrl, PhotoStorageKey) = (url, storageKey);
        }
        else
        {
            previous = BannerStorageKey;
            (BannerPhotoUrl, BannerStorageKey) = (url, storageKey);
        }

        return previous;
    }

    /// <summary>Clears the image and returns its storage key (null if there was none).</summary>
    public string? RemoveImage(ProfileImageKind kind)
    {
        string? previous;
        if (kind == ProfileImageKind.Photo)
        {
            previous = PhotoStorageKey;
            (PhotoUrl, PhotoStorageKey) = (null, null);
        }
        else
        {
            previous = BannerStorageKey;
            (BannerPhotoUrl, BannerStorageKey) = (null, null);
        }

        return previous;
    }

    /// <summary>Replaces the profile's skills. The caller checks that each skill exists and is usable.</summary>
    public void SetSkills(IReadOnlyCollection<Guid> skillIds)
    {
        var wanted = skillIds.ToHashSet();
        _skills.RemoveAll(s => !wanted.Contains(s.SkillId));

        foreach (var skillId in wanted.Where(id => _skills.All(s => s.SkillId != id)))
            _skills.Add(new UserSkill(Id, skillId));
    }

    public void ReplaceEducation(IEnumerable<EducationDetails> entries)
    {
        _education.Clear();
        _education.AddRange(entries.Select(e => Users.Education.Create(Id, e)));
    }

    public void ReplaceCertificates(IEnumerable<CertificateDetails> entries)
    {
        _certificates.Clear();
        _certificates.AddRange(entries.Select(c => Certificate.Create(Id, c)));
    }

    public void ReplaceSocialLinks(IEnumerable<(SocialPlatform Platform, string Url)> links)
    {
        _socialLinks.Clear();
        _socialLinks.AddRange(links.Select(l => SocialLink.Create(Id, l.Platform, l.Url)));
    }

    public void Block(string reason, DateTime now)
    {
        BlockedAt = now;
        BlockReason = reason.Trim();
        RevokeAllRefreshTokens(now);
    }

    public void Unblock()
    {
        BlockedAt = null;
        BlockReason = null;
    }

    public void SetPortfolioPrivate(bool isPrivate) => IsPortfolioPrivate = isPrivate;

    /// <summary>Starts the grace period. Asking again keeps the first date.</summary>
    public Result RequestDeletion(DateTime now)
    {
        if (IsDeleted)
            return UserErrors.NotFound;

        if (IsDeletionPending)
            return Result.Success();

        DeletionRequestedAt = now;
        DeletionScheduledFor = now + DeletionGracePeriod;
        return Result.Success();
    }

    public Result CancelDeletion()
    {
        if (!IsDeletionPending)
            return UserErrors.DeletionNotRequested;

        DeletionRequestedAt = null;
        DeletionScheduledFor = null;
        // New stamp: a deletion run that already loaded this row fails on save instead of deleting after the cancel
        ConcurrencyStamp = Guid.NewGuid().ToString();
        return Result.Success();
    }

    /// <summary>
    /// Wipes the personal data on the row itself and makes it unusable: names become "Deleted user", the email, phone,
    /// password and username are replaced, the profile sections, images and sessions are cleared, and the email is marked
    /// unconfirmed so every public lookup and sign-in treats it as missing. Returns the storage keys of the photo and
    /// banner to delete. The caller removes the data that lives in other tables and Identity's logins, claims and roles.
    /// </summary>
    public IReadOnlyList<string> Anonymize(DateTime now)
    {
        var keys = new[] { PhotoStorageKey, BannerStorageKey }.OfType<string>().ToList();

        FirstName = DeletedFirstName;
        LastName = DeletedLastName;
        Summary = null;
        Availability = UserAvailability.NotLookingForProjects;
        TrackId = null;
        (PhotoUrl, PhotoStorageKey, BannerPhotoUrl, BannerStorageKey) = (null, null, null, null);
        IsStudent = false;
        (University, Faculty, GraduationYear) = (null, null, null);
        IsPortfolioPrivate = true;
        BlockReason = null; // free text written by an admin; BlockedAt stays as the flag

        var placeholder = $"deleted-{Id:N}";
        UserName = placeholder;
        NormalizedUserName = placeholder.ToUpperInvariant();
        Email = null;
        NormalizedEmail = null;
        EmailConfirmed = false;
        PhoneNumber = null;
        PhoneNumberConfirmed = false;
        PasswordHash = null;
        TwoFactorEnabled = false;
        SecurityStamp = Guid.NewGuid().ToString();
        ConcurrencyStamp = Guid.NewGuid().ToString();
        LockoutEnabled = true;
        LockoutEnd = DateTimeOffset.MaxValue;

        _skills.Clear();
        _education.Clear();
        _certificates.Clear();
        _socialLinks.Clear();
        RevokeAllRefreshTokens(now);
        _refreshTokens.Clear();

        DeletionScheduledFor ??= now;
        AccountDeletedAt = now;
        return keys;
    }

    public RefreshToken AddRefreshToken(string tokenHash, DateTime expiresAt, DateTime now)
    {
        var token = RefreshToken.Create(Id, tokenHash, expiresAt, now);
        _refreshTokens.Add(token);
        return token;
    }

    public void RevokeAllRefreshTokens(DateTime now)
    {
        foreach (var token in _refreshTokens.Where(t => t.IsActive(now)))
            token.Revoke(now);
    }

    private static string? NullIfEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
