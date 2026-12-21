using FluentValidation;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Email;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Domain.Common;
using Freeqy.Domain.Moderation;
using Freeqy.Domain.Users;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Freeqy.Application.Features.Admin;

/// <summary>An account as admins see it (email included: admin routes only).</summary>
public sealed record AdminUserResponse(
    Guid Id,
    string UserName,
    string Email,
    string FirstName,
    string LastName,
    string? PhotoUrl,
    bool EmailConfirmed,
    bool IsBlocked,
    DateTime? BlockedAt,
    IReadOnlyList<string> Roles,
    DateTime CreatedAt,
    int OpenReportCount);

public sealed record AdminUserCounts(
    int ProjectsOwned,
    int ProjectMemberships,
    int Teams,
    int ReportsAgainst,
    int OpenReportsAgainst,
    int ReportsFiled,
    int UsersBlockedByThem,
    int BlockedByOthers);

public sealed record AdminUserDetailsResponse(
    Guid Id,
    string UserName,
    string Email,
    string? PhoneNumber,
    string FirstName,
    string LastName,
    string? PhotoUrl,
    bool EmailConfirmed,
    bool IsBlocked,
    DateTime? BlockedAt,
    string? BlockReason,
    IReadOnlyList<string> Roles,
    DateTime CreatedAt,
    int OpenReportCount,
    AdminUserCounts Counts);

// ---------- List ----------

/// <summary>
/// Admin: accounts, newest first. <paramref name="Search"/> matches first or last name, username or email (contains).
/// <paramref name="Role"/> is a platform role (Admin, User).
/// </summary>
public sealed record ListAdminUsersQuery(
    string? Search = null,
    bool? Blocked = null,
    bool? Confirmed = null,
    string? Role = null,
    int Page = 1,
    int PageSize = Paging.DefaultPageSize) : IQuery<PagedResponse<AdminUserResponse>>;

internal sealed class ListAdminUsersQueryValidator : AbstractValidator<ListAdminUsersQuery>
{
    public ListAdminUsersQueryValidator()
    {
        RuleFor(x => x.Search).MaximumLength(100);
        RuleFor(x => x.Role)
            .Must(role => Roles.All.Contains(role!, StringComparer.OrdinalIgnoreCase))
            .When(x => !string.IsNullOrWhiteSpace(x.Role))
            .WithMessage($"Role must be one of: {string.Join(", ", Roles.All)}.");
        this.ValidPaging(x => x.Page, x => x.PageSize);
    }
}

public sealed class ListAdminUsersQueryHandler(IApplicationDbContext db)
    : IQueryHandler<ListAdminUsersQuery, PagedResponse<AdminUserResponse>>
{
    public async ValueTask<Result<PagedResponse<AdminUserResponse>>> Handle(ListAdminUsersQuery query, CancellationToken cancellationToken)
    {
        var users = db.Users.AsQueryable();

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var search = query.Search.Trim();
            users = users.Where(u => u.FirstName.Contains(search) || u.LastName.Contains(search) ||
                                     u.UserName!.Contains(search) || u.Email!.Contains(search));
        }

        if (query.Blocked is { } blocked)
            users = blocked ? users.Where(u => u.BlockedAt != null) : users.Where(u => u.BlockedAt == null);

        if (query.Confirmed is { } confirmed)
            users = users.Where(u => u.EmailConfirmed == confirmed);

        if (!string.IsNullOrWhiteSpace(query.Role))
        {
            var normalized = query.Role.Trim().ToUpperInvariant();
            var roleIds = db.IdentityRoles().Where(r => r.NormalizedName == normalized).Select(r => r.Id);
            var userIds = db.IdentityUserRoles().Where(ur => roleIds.Contains(ur.RoleId)).Select(ur => ur.UserId);
            users = users.Where(u => userIds.Contains(u.Id));
        }

        var page = await users
            .OrderByDescending(u => u.CreatedAt)
            .ThenByDescending(u => u.Id)
            .Select(u => new
            {
                u.Id,
                u.UserName,
                u.Email,
                u.FirstName,
                u.LastName,
                u.PhotoUrl,
                u.EmailConfirmed,
                u.BlockedAt,
                u.CreatedAt,
                OpenReportCount = db.Reports.Count(r => r.TargetOwnerId == u.Id &&
                                                        (r.Status == ReportStatus.Open || r.Status == ReportStatus.InReview))
            })
            .ToPagedAsync(query.Page, query.PageSize, cancellationToken);

        var roles = await db.RolesOfAsync(page.Items.Select(u => u.Id).ToList(), cancellationToken);

        var items = page.Items
            .Select(u => new AdminUserResponse(
                u.Id, u.UserName ?? string.Empty, u.Email ?? string.Empty, u.FirstName, u.LastName, u.PhotoUrl, u.EmailConfirmed,
                u.BlockedAt != null, u.BlockedAt, roles.GetValueOrDefault(u.Id) ?? [], u.CreatedAt, u.OpenReportCount))
            .ToList();

        return new PagedResponse<AdminUserResponse>(items, page.Page, page.PageSize, page.TotalCount);
    }
}

// ---------- Details ----------

public sealed record GetAdminUserQuery(Guid UserId) : IQuery<AdminUserDetailsResponse>;

public sealed class GetAdminUserQueryHandler(IApplicationDbContext db) : IQueryHandler<GetAdminUserQuery, AdminUserDetailsResponse>
{
    public async ValueTask<Result<AdminUserDetailsResponse>> Handle(GetAdminUserQuery query, CancellationToken cancellationToken)
    {
        var id = query.UserId;
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id, cancellationToken);
        if (user is null)
            return UserErrors.NotFound;

        var reportsAgainst = await db.Reports.CountAsync(r => r.TargetOwnerId == id, cancellationToken);
        var openReportsAgainst = await db.Reports.CountAsync(
            r => r.TargetOwnerId == id && (r.Status == ReportStatus.Open || r.Status == ReportStatus.InReview), cancellationToken);

        var counts = new AdminUserCounts(
            await db.Projects.CountAsync(p => p.OwnerUserId == id, cancellationToken),
            await db.Projects.CountAsync(p => p.Members.Any(m => m.UserId == id), cancellationToken),
            await db.Teams.CountAsync(t => t.Members.Any(m => m.UserId == id), cancellationToken),
            reportsAgainst,
            openReportsAgainst,
            await db.Reports.CountAsync(r => r.ReporterId == id, cancellationToken),
            await db.UserBlocks.CountAsync(b => b.BlockerId == id, cancellationToken),
            await db.UserBlocks.CountAsync(b => b.BlockedId == id, cancellationToken));

        var roles = await db.RolesOfAsync([id], cancellationToken);

        return new AdminUserDetailsResponse(
            user.Id, user.UserName ?? string.Empty, user.Email ?? string.Empty, user.PhoneNumber, user.FirstName, user.LastName,
            user.PhotoUrl, user.EmailConfirmed, user.IsBlocked, user.BlockedAt, user.BlockReason, roles.GetValueOrDefault(id) ?? [],
            user.CreatedAt, openReportsAgainst, counts);
    }
}

// ---------- Shared ----------

internal static class AdminQueries
{
    public static IQueryable<IdentityUserRole<Guid>> IdentityUserRoles(this IApplicationDbContext db) => db.UserRoles;

    public static IQueryable<IdentityRole<Guid>> IdentityRoles(this IApplicationDbContext db) => db.Roles;

    /// <summary>Role names per user, in one query.</summary>
    public static async Task<Dictionary<Guid, List<string>>> RolesOfAsync(
        this IApplicationDbContext db, IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken)
    {
        if (userIds.Count == 0)
            return [];

        var rows = await db.IdentityUserRoles()
            .Where(ur => userIds.Contains(ur.UserId))
            .Join(db.IdentityRoles(), ur => ur.RoleId, r => r.Id, (ur, r) => new { ur.UserId, r.Name })
            .ToListAsync(cancellationToken);

        return rows
            .GroupBy(r => r.UserId)
            .ToDictionary(g => g.Key, g => g.Select(r => r.Name ?? string.Empty).Order().ToList());
    }

    /// <summary>Admin block of an account: admins can't be blocked; every session is revoked.</summary>
    public static async Task<Result> BlockAccountAsync(
        this IApplicationDbContext db, UserManager<User> userManager, Guid userId, string reason, DateTime now, CancellationToken cancellationToken)
    {
        var user = await db.Users.Include(u => u.RefreshTokens).FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user is null)
            return UserErrors.NotFound;

        if (await userManager.IsInRoleAsync(user, Roles.Admin))
            return UserErrors.CannotBlockAdmin;

        if (!user.IsBlocked)
            user.Block(reason, now);

        return Result.Success();
    }

    /// <summary>
    /// Tells the owner their account was blocked. Call it after the block is saved. An email failure is logged and
    /// never fails the request; an account without an email (deleted) is skipped.
    /// </summary>
    public static async Task SendAccountBlockedEmailAsync(
        this IEmailService emailService, User user, string reason, ILogger logger, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(user.Email))
            return;

        try
        {
            await emailService.SendAccountBlockedAsync(user, reason, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not send the account-blocked email to user {UserId}", user.Id);
        }
    }
}
