using Eighty80.Domain.Entities;
using Eighty80.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Eighty80.Infrastructure.Persistence.Configurations;

internal sealed class WebhookEventConfiguration : IEntityTypeConfiguration<WebhookEvent>
{
    public void Configure(EntityTypeBuilder<WebhookEvent> builder)
    {
        builder.ToTable("events", t =>
        {
            t.HasCheckConstraint("ck_events_score", "score IS NULL OR (score >= 0.0 AND score <= 1.0)");
            t.HasCheckConstraint("ck_events_route", "route IN ('pending','forwarded','review','quarantined','unscored','held')");
        });

        builder.HasStorageParameter("fillfactor", 80);
        builder.HasStorageParameter("autovacuum_vacuum_scale_factor", 0.01);

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(x => x.EndpointId).HasColumnName("endpoint_id").IsRequired();
        builder.Property(x => x.IdempotencyKey).HasColumnName("idempotency_key");
        builder.Property(x => x.SourceLabel).HasColumnName("source_label").IsRequired();
        builder.Property(x => x.PayloadTruncated).HasColumnName("payload_truncated").HasDefaultValue(false).IsRequired();
        builder.Property(x => x.RuleVersion).HasColumnName("rule_version").IsRequired();
        builder.Property(x => x.AiProviderUsed).HasColumnName("ai_provider_used");
        builder.Property(x => x.Score).HasColumnName("score").HasColumnType("real");

        builder.Property(x => x.Route)
            .HasColumnName("route")
            .HasConversion(
                v => v.ToString().ToLowerInvariant(),
                v => Enum.Parse<EventRoute>(v, ignoreCase: true))
            .IsRequired();

        builder.Property(x => x.DecisionMs).HasColumnName("decision_ms");
        builder.Property(x => x.TokensIn).HasColumnName("tokens_in");
        builder.Property(x => x.Feedback).HasColumnName("feedback");
        builder.Property(x => x.ReceivedAt).HasColumnName("received_at").HasDefaultValueSql("now()").IsRequired();
        builder.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("now()").IsRequired();

        builder.HasIndex(x => new { x.EndpointId, x.ReceivedAt })
            .HasDatabaseName("ix_events_ep_time")
            .IsDescending(false, true);

        builder.HasIndex(x => new { x.EndpointId, x.Route, x.ReceivedAt })
            .HasDatabaseName("ix_events_ep_route")
            .IsDescending(false, false, true);

        builder.HasIndex(x => new { x.EndpointId, x.IdempotencyKey })
            .HasDatabaseName("ux_events_idem")
            .IsUnique()
            .HasFilter("idempotency_key IS NOT NULL AND idempotency_key <> ''");

        builder.HasOne(x => x.Endpoint)
            .WithMany(x => x.Events)
            .HasForeignKey(x => x.EndpointId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
