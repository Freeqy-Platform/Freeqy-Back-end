using Freeqy.Domain.Catalog;
using Freeqy.Domain.Teams;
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
    DbSet<UserSkill> UserSkills { get; }

    DbSet<Track> Tracks { get; }
    DbSet<Skill> Skills { get; }
    DbSet<Technology> Technologies { get; }
    DbSet<Category> Categories { get; }

    DbSet<Team> Teams { get; }
    DbSet<TeamMember> TeamMembers { get; }
    DbSet<TeamInvitation> TeamInvitations { get; }

    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);
}
