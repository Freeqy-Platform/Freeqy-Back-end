using Freeqy.Domain.Catalog;
using Freeqy.Domain.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Freeqy.Infrastructure.Persistence.Configurations;

internal sealed class UserConfiguration : IEntityTypeConfiguration<User>
{
    public void Configure(EntityTypeBuilder<User> builder)
    {
        builder.ToTable("Users");

        builder.Property(u => u.FirstName).HasMaxLength(100).IsRequired();
        builder.Property(u => u.LastName).HasMaxLength(100).IsRequired();
        builder.Property(u => u.PhotoUrl).HasMaxLength(1024);
        builder.Property(u => u.BannerPhotoUrl).HasMaxLength(1024);
        builder.Property(u => u.Summary).HasMaxLength(2000);
        builder.Property(u => u.University).HasMaxLength(200);
        builder.Property(u => u.Faculty).HasMaxLength(200);
        builder.Property(u => u.BlockReason).HasMaxLength(500);
        builder.Property(u => u.Availability).HasConversion<string>().HasMaxLength(32);
        builder.Property(u => u.PhotoStorageKey).HasMaxLength(512);
        builder.Property(u => u.BannerStorageKey).HasMaxLength(512);

        builder.Ignore(u => u.FullName);
        builder.Ignore(u => u.IsBlocked);
        builder.Ignore(u => u.IsDeletionPending);
        builder.Ignore(u => u.IsDeleted);
        builder.HasIndex(u => u.DeletionScheduledFor).HasFilter("[DeletionScheduledFor] IS NOT NULL AND [AccountDeletedAt] IS NULL");

        // A deactivated track stays on profiles; tracks are never deleted, but don't let a delete wipe users
        builder.HasOne<Track>().WithMany().HasForeignKey(u => u.TrackId).OnDelete(DeleteBehavior.SetNull);
        builder.HasIndex(u => u.TrackId);
        builder.HasIndex(u => u.University);
        builder.HasIndex(u => new { u.EmailConfirmed, u.BlockedAt, u.Availability });

        builder.HasMany(u => u.RefreshTokens).WithOne().HasForeignKey(t => t.UserId).OnDelete(DeleteBehavior.Cascade);
        builder.HasMany(u => u.Skills).WithOne().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
        builder.HasMany(u => u.Education).WithOne().HasForeignKey(e => e.UserId).OnDelete(DeleteBehavior.Cascade);
        builder.HasMany(u => u.Certificates).WithOne().HasForeignKey(c => c.UserId).OnDelete(DeleteBehavior.Cascade);
        builder.HasMany(u => u.SocialLinks).WithOne().HasForeignKey(l => l.UserId).OnDelete(DeleteBehavior.Cascade);

        builder.Navigation(u => u.RefreshTokens).UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.Navigation(u => u.Skills).UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.Navigation(u => u.Education).UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.Navigation(u => u.Certificates).UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.Navigation(u => u.SocialLinks).UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}

internal sealed class UserSkillConfiguration : IEntityTypeConfiguration<UserSkill>
{
    public void Configure(EntityTypeBuilder<UserSkill> builder)
    {
        builder.ToTable("UserSkills");
        builder.HasKey(us => new { us.UserId, us.SkillId });

        builder.HasOne<Skill>().WithMany().HasForeignKey(us => us.SkillId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(us => us.SkillId);
    }
}

internal sealed class EducationConfiguration : IEntityTypeConfiguration<Education>
{
    public void Configure(EntityTypeBuilder<Education> builder)
    {
        builder.ToTable("UserEducation");
        builder.HasKey(e => e.Id);

        builder.Property(e => e.Institution).HasMaxLength(200).IsRequired();
        builder.Property(e => e.Degree).HasMaxLength(100);
        builder.Property(e => e.FieldOfStudy).HasMaxLength(100);
        builder.Property(e => e.Grade).HasMaxLength(20);
        builder.Property(e => e.Description).HasMaxLength(1000);
    }
}

internal sealed class CertificateConfiguration : IEntityTypeConfiguration<Certificate>
{
    public void Configure(EntityTypeBuilder<Certificate> builder)
    {
        builder.ToTable("UserCertificates");
        builder.HasKey(c => c.Id);

        builder.Property(c => c.Name).HasMaxLength(200).IsRequired();
        builder.Property(c => c.Issuer).HasMaxLength(200);
        builder.Property(c => c.CredentialId).HasMaxLength(200);
        builder.Property(c => c.CredentialUrl).HasMaxLength(1024);
    }
}

internal sealed class SocialLinkConfiguration : IEntityTypeConfiguration<SocialLink>
{
    public void Configure(EntityTypeBuilder<SocialLink> builder)
    {
        builder.ToTable("UserSocialLinks");
        builder.HasKey(l => l.Id);

        builder.Property(l => l.Platform).HasConversion<string>().HasMaxLength(32);
        builder.Property(l => l.Url).HasMaxLength(1024).IsRequired();

        builder.HasIndex(l => new { l.UserId, l.Platform }).IsUnique();
    }
}

internal sealed class RefreshTokenConfiguration : IEntityTypeConfiguration<RefreshToken>
{
    public void Configure(EntityTypeBuilder<RefreshToken> builder)
    {
        builder.ToTable("RefreshTokens");
        builder.HasKey(t => t.Id);
        builder.Ignore(t => t.IsRevoked);

        builder.Property(t => t.TokenHash).HasMaxLength(64).IsRequired();
        builder.Property(t => t.ReplacedByTokenHash).HasMaxLength(64);

        builder.HasIndex(t => t.TokenHash).IsUnique();
        builder.HasIndex(t => new { t.UserId, t.RevokedAt });
    }
}
