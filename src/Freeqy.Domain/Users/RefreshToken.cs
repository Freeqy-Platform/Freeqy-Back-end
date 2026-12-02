using Freeqy.Domain.Common;

namespace Freeqy.Domain.Users;

/// <summary>
/// A refresh token, stored only as a SHA-256 hash. Each use rotates it: the old token is revoked
/// and points at its replacement. Presenting an already rotated token means it leaked, so every
/// active token of that user is revoked.
/// </summary>
public sealed class RefreshToken : Entity
{
    private RefreshToken() { }

    public Guid UserId { get; private set; }
    public string TokenHash { get; private set; } = string.Empty;
    public DateTime CreatedAt { get; private set; }
    public DateTime ExpiresAt { get; private set; }
    public DateTime? RevokedAt { get; private set; }
    public string? ReplacedByTokenHash { get; private set; }

    public bool IsExpired(DateTime now) => now >= ExpiresAt;
    public bool IsRevoked => RevokedAt.HasValue;
    public bool IsActive(DateTime now) => !IsRevoked && !IsExpired(now);

    internal static RefreshToken Create(Guid userId, string tokenHash, DateTime expiresAt, DateTime now) =>
        new()
        {
            UserId = userId,
            TokenHash = tokenHash,
            CreatedAt = now,
            ExpiresAt = expiresAt
        };

    public void Revoke(DateTime now, string? replacedByTokenHash = null)
    {
        if (IsRevoked) return;

        RevokedAt = now;
        ReplacedByTokenHash = replacedByTokenHash;
    }
}
