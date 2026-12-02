using Freeqy.Domain.Common;
using Microsoft.AspNetCore.Identity;

namespace Freeqy.Domain.Users;

public sealed class User : IdentityUser<Guid>, IAuditable
{
    private readonly List<RefreshToken> _refreshTokens = [];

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

    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public string? PhotoUrl { get; set; }
    public string? BannerPhotoUrl { get; set; }
    public string? Summary { get; set; }
    public UserAvailability Availability { get; set; } = UserAvailability.Available;

    // Graduation-project context
    public string? University { get; set; }
    public string? Faculty { get; set; }
    public int? GraduationYear { get; set; }

    public DateTime? BlockedAt { get; private set; }
    public string? BlockReason { get; private set; }
    public bool IsBlocked => BlockedAt.HasValue;

    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }

    public IReadOnlyCollection<RefreshToken> RefreshTokens => _refreshTokens.AsReadOnly();

    public string FullName => $"{FirstName} {LastName}".Trim();

    public void Block(string reason, DateTime now)
    {
        BlockedAt = now;
        BlockReason = reason;
        RevokeAllRefreshTokens(now);
    }

    public void Unblock()
    {
        BlockedAt = null;
        BlockReason = null;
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
}
