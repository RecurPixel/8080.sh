using Eighty80.Domain.Entities;
using Eighty80.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Eighty80.Infrastructure.Persistence.Configurations;

internal sealed class DestinationConfiguration : IEntityTypeConfiguration<Destination>
{
    public void Configure(EntityTypeBuilder<Destination> builder)
    {
        builder.ToTable("destinations", t =>
        {
            t.HasCheckConstraint(
                "ck_destinations_channel",
                "channel IN ('webhook','slack','discord','teams','telegram','googlechat','pagerduty','ntfy','pushover')");
        });

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(x => x.EndpointId).HasColumnName("endpoint_id").IsRequired();

        builder.Property(x => x.Channel)
            .HasColumnName("channel")
            .HasConversion(
                v => v.ToString().ToLowerInvariant(),
                v => Enum.Parse<DestinationChannel>(v, ignoreCase: true))
            .IsRequired();

        builder.Property(x => x.ConfigJsonEnc).HasColumnName("config_json_enc").HasColumnType("bytea").IsRequired();
        builder.Property(x => x.Enabled).HasColumnName("enabled").HasDefaultValue(true).IsRequired();
        builder.Property(x => x.ConsecutiveFailures).HasColumnName("consecutive_failures").HasDefaultValue(0).IsRequired();
        builder.Property(x => x.DisabledAt).HasColumnName("disabled_at");
        builder.Property(x => x.DisabledReason).HasColumnName("disabled_reason");
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()").IsRequired();

        builder.HasOne(x => x.Endpoint)
            .WithMany(x => x.Destinations)
            .HasForeignKey(x => x.EndpointId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
