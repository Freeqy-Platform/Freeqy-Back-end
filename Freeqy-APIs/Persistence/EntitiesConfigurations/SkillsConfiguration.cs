namespace Freeqy_APIs.Persistence.EntitiesConfigurations;

public class SkillsConfiguration : IEntityTypeConfiguration<Skill>
{
	public void Configure(EntityTypeBuilder<Skill> builder)
	{
		builder.Property(x => x.Name).HasMaxLength(50);
	}
}