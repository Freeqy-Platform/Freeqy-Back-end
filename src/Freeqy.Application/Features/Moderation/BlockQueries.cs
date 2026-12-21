using Freeqy.Application.Abstractions.Data;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Moderation;

/// <summary>
/// Blocks between users are mutual in effect: whoever blocked whom, the two can't reach each other. Use these helpers so
/// every module reads them the same way.
/// </summary>
public static class BlockQueries
{
    /// <summary>True when either user blocked the other.</summary>
    public static Task<bool> IsBlockedBetweenAsync(this IApplicationDbContext db, Guid userA, Guid userB, CancellationToken cancellationToken) =>
        db.UserBlocks.AnyAsync(b =>
            b.BlockerId == userA && b.BlockedId == userB ||
            b.BlockerId == userB && b.BlockedId == userA, cancellationToken);

    /// <summary>
    /// The users <paramref name="userId"/> blocked or was blocked by, as a subquery to compose into other queries
    /// (<c>!db.BlockedWith(me).Contains(u.Id)</c>). Null (anonymous) gives an empty set.
    /// </summary>
    public static IQueryable<Guid> BlockedWith(this IApplicationDbContext db, Guid? userId) =>
        db.UserBlocks.Where(b => b.BlockerId == userId).Select(b => b.BlockedId)
            .Concat(db.UserBlocks.Where(b => b.BlockedId == userId).Select(b => b.BlockerId));

    /// <summary>Which of <paramref name="userIds"/> are blocked with <paramref name="userId"/> either way.</summary>
    public static async Task<HashSet<Guid>> BlockedAmongAsync(
        this IApplicationDbContext db, Guid userId, IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken)
    {
        if (userIds.Count == 0)
            return [];

        var ids = await db.BlockedWith(userId).Where(id => userIds.Contains(id)).ToListAsync(cancellationToken);
        return [.. ids];
    }
}
