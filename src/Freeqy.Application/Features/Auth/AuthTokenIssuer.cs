using System.Security.Cryptography;
using System.Text;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Domain.Users;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace Freeqy.Application.Features.Auth;

public sealed record AuthResponse(
    Guid UserId,
    string UserName,
    string FirstName,
    string LastName,
    string Email,
    IReadOnlyList<string> Roles,
    string AccessToken,
    DateTime AccessTokenExpiresAt,
    string RefreshToken,
    DateTime RefreshTokenExpiresAt);

public sealed class RefreshTokenOptions
{
    public const string SectionName = "Jwt";

    public int RefreshTokenLifetimeDays { get; init; } = 15;
}

/// <summary>
/// Issues an access token plus a new refresh token (stored hashed) for a signed-in user.
/// Shared by login, external login and refresh.
/// </summary>
public sealed class AuthTokenIssuer(
    IApplicationDbContext dbContext,
    UserManager<User> userManager,
    IJwtProvider jwtProvider,
    TimeProvider timeProvider,
    IOptions<RefreshTokenOptions> options)
{
    public async Task<AuthResponse> IssueAsync(User user, RefreshToken? rotatedFrom, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var roles = (await userManager.GetRolesAsync(user)).ToList();

        var accessToken = jwtProvider.CreateAccessToken(user, roles);

        var rawRefreshToken = RefreshTokenHasher.Generate();
        var hash = RefreshTokenHasher.Hash(rawRefreshToken);
        var refreshToken = user.AddRefreshToken(hash, now.AddDays(options.Value.RefreshTokenLifetimeDays), now);

        rotatedFrom?.Revoke(now, replacedByTokenHash: hash);

        await dbContext.SaveChangesAsync(cancellationToken);

        return new AuthResponse(
            user.Id,
            user.UserName!,
            user.FirstName,
            user.LastName,
            user.Email!,
            roles,
            accessToken.Token,
            accessToken.ExpiresAt,
            rawRefreshToken,
            refreshToken.ExpiresAt);
    }
}

/// <summary>
/// Refresh tokens are 64 random bytes. Only their SHA-256 hash is stored, so a database leak
/// doesn't hand out working tokens.
/// </summary>
public static class RefreshTokenHasher
{
    public static string Generate() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));

    public static string Hash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
