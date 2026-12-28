using Eighty80.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Eighty80.Infrastructure.Persistence.Configurations;

internal sealed class EndpointRuleConfiguration : IEntityTypeConfiguration<EndpointRule>
{
    public void Configure(EntityTypeBuilder<EndpointRule> builder)
    {
        builder.ToTable("endpoint_rules");

        builder.HasKey(x => new { x.EndpointId, x.Version });
        builder.Property(x => x.EndpointId).HasColumnName("endpoint_id").ValueGeneratedNever();
        builder.Property(x => x.Version).HasColumnName("version").ValueGeneratedNever();
        builder.Property(x => x.RuleText).HasColumnName("rule_text").HasMaxLength(200).IsRequired();
        builder.Property(x => x.RuleMode).HasColumnName("rule_mode").HasDefaultValue("ai_bool").IsRequired();
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()").IsRequired();

        builder.HasOne(x => x.Endpoint)
            .WithMany(x => x.Rules)
            .HasForeignKey(x => x.EndpointId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
