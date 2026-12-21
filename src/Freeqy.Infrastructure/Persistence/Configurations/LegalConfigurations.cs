using Freeqy.Domain.Legal;
using Freeqy.Domain.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Freeqy.Infrastructure.Persistence.Configurations;

internal sealed class LegalDocumentConfiguration : IEntityTypeConfiguration<LegalDocument>
{
    public void Configure(EntityTypeBuilder<LegalDocument> builder)
    {
        builder.ToTable("LegalDocuments");
        builder.HasKey(d => d.Id);

        builder.Property(d => d.Type).HasConversion<string>().HasMaxLength(20);
        builder.Property(d => d.Title).HasMaxLength(LegalDocument.TitleMaxLength).IsRequired();
        builder.Property(d => d.Content).HasMaxLength(LegalDocument.ContentMaxLength);
        builder.Property(d => d.Url).HasMaxLength(LegalDocument.UrlMaxLength);
        builder.Property(d => d.ChangeSummary).HasMaxLength(LegalDocument.SummaryMaxLength);

        // Published by an admin whose account may later be deleted (kept as an anonymous row), so no cascade
        builder.HasOne<User>().WithMany().HasForeignKey(d => d.PublishedById).OnDelete(DeleteBehavior.NoAction);

        builder.HasIndex(d => new { d.Type, d.Version }).IsUnique();
    }
}

internal sealed class LegalAcceptanceConfiguration : IEntityTypeConfiguration<LegalAcceptance>
{
    public void Configure(EntityTypeBuilder<LegalAcceptance> builder)
    {
        builder.ToTable("LegalAcceptances");
        builder.HasKey(a => a.Id);

        builder.Property(a => a.Type).HasConversion<string>().HasMaxLength(20);
        builder.Property(a => a.IpAddress).HasMaxLength(LegalAcceptance.IpAddressMaxLength);

        builder.HasOne<User>().WithMany().HasForeignKey(a => a.UserId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<LegalDocument>().WithMany().HasForeignKey(a => a.DocumentId).OnDelete(DeleteBehavior.NoAction);

        builder.HasIndex(a => new { a.UserId, a.DocumentId }).IsUnique();
        builder.HasIndex(a => new { a.UserId, a.Type, a.Version });
    }
}
