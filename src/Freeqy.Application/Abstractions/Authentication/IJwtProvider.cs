using Freeqy.Domain.Users;

namespace Freeqy.Application.Abstractions.Authentication;

public sealed record AccessToken(string Token, DateTime ExpiresAt);

public interface IJwtProvider
{
    AccessToken CreateAccessToken(User user, IEnumerable<string> roles);
}

/// <summary>
/// The caller of the current request. Id is null for anonymous requests.
/// </summary>
public interface ICurrentUser
{
    Guid? Id { get; }
    bool IsAuthenticated { get; }
    bool IsInRole(string role);
}
