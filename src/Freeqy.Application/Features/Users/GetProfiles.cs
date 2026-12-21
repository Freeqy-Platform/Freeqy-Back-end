using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Application.Features.Legal;
using Freeqy.Application.Features.Moderation;
using Freeqy.Domain.Common;
using Freeqy.Domain.Users;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Users;

// ---------- Me ----------

public sealed record GetMyProfileQuery : IQuery<MyProfileResponse>;

public sealed class GetMyProfileQueryHandler(IApplicationDbContext db, ICurrentUser currentUser, UserManager<User> userManager)
    : IQueryHandler<GetMyProfileQuery, MyProfileResponse>
{
    public async ValueTask<Result<MyProfileResponse>> Handle(GetMyProfileQuery query, CancellationToken cancellationToken)
    {
        var user = await db.Users
            .AsNoTracking()
            .WithProfileSections()
            .FirstOrDefaultAsync(u => u.Id == currentUser.Id, cancellationToken);
        if (user is null)
            return UserErrors.NotFound;

        var profile = await ProfileReader.BuildAsync(db, user, includePendingSkills: true, cancellationToken);
        var roles = await userManager.GetRolesAsync(user);

        var mustAcceptTerms = await db.MustAcceptAsync(user.Id, cancellationToken);

        return new MyProfileResponse(
            profile,
            new AccountResponse(user.Email!, user.EmailConfirmed, user.PhoneNumber, roles.Order().ToList()),
            mustAcceptTerms,
            user.IsDeletionPending ? user.DeletionScheduledFor : null);
    }
}

// ---------- Public ----------

/// <summary>
/// Someone's public profile, by id or by username (exactly one of them). Blocked and unconfirmed
/// accounts are reported as not found, and so is a user the signed-in caller blocked or was blocked by.
/// </summary>
public sealed record GetPublicProfileQuery(Guid? UserId, string? UserName) : IQuery<PublicProfileResponse>;

public sealed class GetPublicProfileQueryHandler(IApplicationDbContext db, UserManager<User> userManager, ICurrentUser currentUser)
    : IQueryHandler<GetPublicProfileQuery, PublicProfileResponse>
{
    public async ValueTask<Result<PublicProfileResponse>> Handle(GetPublicProfileQuery query, CancellationToken cancellationToken)
    {
        var users = db.Users.AsNoTracking().Where(u => u.BlockedAt == null && u.EmailConfirmed);

        if (query.UserId is { } id)
        {
            users = users.Where(u => u.Id == id);
        }
        else if (!string.IsNullOrWhiteSpace(query.UserName))
        {
            var normalized = userManager.NormalizeName(query.UserName.Trim());
            users = users.Where(u => u.NormalizedUserName == normalized);
        }
        else
        {
            return UserErrors.NotFound;
        }

        if (currentUser.Id is { } me)
        {
            var blocked = db.BlockedWith(me);
            users = users.Where(u => !blocked.Contains(u.Id));
        }

        var user = await users.WithProfileSections().FirstOrDefaultAsync(cancellationToken);
        if (user is null)
            return UserErrors.NotFound;

        return await ProfileReader.BuildAsync(db, user, includePendingSkills: false, cancellationToken);
    }
}
