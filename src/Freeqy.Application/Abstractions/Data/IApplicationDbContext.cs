using Freeqy.Domain.Users;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Abstractions.Data;

/// <summary>
/// The persistence surface handlers work with. Implemented by the EF Core DbContext in Infrastructure.
/// Handlers query DbSets directly (no generic repositories) and call SaveChangesAsync once per use case.
/// </summary>
public interface IApplicationDbContext
{
    DbSet<User> Users { get; }
    DbSet<RefreshToken> RefreshTokens { get; }

    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);
}
