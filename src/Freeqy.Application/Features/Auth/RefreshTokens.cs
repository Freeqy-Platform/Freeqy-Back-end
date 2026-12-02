using FluentValidation;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Domain.Common;
using Freeqy.Domain.Users;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Auth;

public sealed record RefreshTokenCommand(string RefreshToken) : ICommand<AuthResponse>;

internal sealed class RefreshTokenCommandValidator : AbstractValidator<RefreshTokenCommand>
{
    public RefreshTokenCommandValidator()
    {
        RuleFor(x => x.RefreshToken).NotEmpty();
    }
}

public sealed class RefreshTokenCommandHandler(
    IApplicationDbContext dbContext,
    AuthTokenIssuer tokenIssuer,
    TimeProvider timeProvider) : ICommandHandler<RefreshTokenCommand, AuthResponse>
{
    public async ValueTask<Result<AuthResponse>> Handle(RefreshTokenCommand command, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var hash = RefreshTokenHasher.Hash(command.RefreshToken);

        var token = await dbContext.RefreshTokens.SingleOrDefaultAsync(t => t.TokenHash == hash, cancellationToken);
        if (token is null)
            return UserErrors.InvalidRefreshToken;

        if (token.IsRevoked)
        {
            // A rotated token was used again: someone else has it. Sign the user out everywhere.
            await dbContext.RefreshTokens
                .Where(t => t.UserId == token.UserId && t.RevokedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), cancellationToken);

            return UserErrors.InvalidRefreshToken;
        }

        if (token.IsExpired(now))
            return UserErrors.InvalidRefreshToken;

        var user = await dbContext.Users.SingleOrDefaultAsync(u => u.Id == token.UserId, cancellationToken);
        if (user is null)
            return UserErrors.InvalidRefreshToken;

        if (user.IsBlocked)
            return UserErrors.Blocked;

        return await tokenIssuer.IssueAsync(user, rotatedFrom: token, cancellationToken);
    }
}

/// <summary>
/// Logout: revokes the given refresh token. Succeeds even for unknown tokens.
/// </summary>
public sealed record RevokeRefreshTokenCommand(string RefreshToken) : ICommand;

internal sealed class RevokeRefreshTokenCommandValidator : AbstractValidator<RevokeRefreshTokenCommand>
{
    public RevokeRefreshTokenCommandValidator()
    {
        RuleFor(x => x.RefreshToken).NotEmpty();
    }
}

public sealed class RevokeRefreshTokenCommandHandler(IApplicationDbContext dbContext, TimeProvider timeProvider)
    : ICommandHandler<RevokeRefreshTokenCommand>
{
    public async ValueTask<Result> Handle(RevokeRefreshTokenCommand command, CancellationToken cancellationToken)
    {
        var hash = RefreshTokenHasher.Hash(command.RefreshToken);

        var token = await dbContext.RefreshTokens.SingleOrDefaultAsync(t => t.TokenHash == hash, cancellationToken);
        if (token is null)
            return Result.Success();

        token.Revoke(timeProvider.GetUtcNow().UtcDateTime);
        await dbContext.SaveChangesAsync(cancellationToken);

        return Result.Success();
    }
}
