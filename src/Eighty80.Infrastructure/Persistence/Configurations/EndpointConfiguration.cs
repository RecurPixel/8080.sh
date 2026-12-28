using Eighty80.Domain.Entities;
using Eighty80.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Eighty80.Infrastructure.Persistence.Configurations;

internal sealed class EndpointConfiguration : IEntityTypeConfiguration<Endpoint>
{
    public void Configure(EntityTypeBuilder<Endpoint> builder)
    {
        builder.ToTable("endpoints", t =>
        {
            t.HasCheckConstraint("ck_endpoints_threshold", "threshold BETWEEN 0.05 AND 0.99");
            t.HasCheckConstraint("ck_endpoints_review_floor", "review_floor >= 0 AND review_floor < threshold");
            t.HasCheckConstraint("ck_endpoints_status", "status IN ('active','paused','expired')");
            t.HasCheckConstraint(
                "ck_endpoints_source_preset",
                "source_preset IN ('generic','stripe','github','sentry','paddle','stdwebhooks','notify')");
        });

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(x => x.AccountId).HasColumnName("account_id");
        builder.Property(x => x.Slug).HasColumnName("slug").IsRequired();

        builder.Property(x => x.IngestTokenHash)
            .HasColumnName("ingest_token_hash")
            .HasColumnType("char(64)")
            .IsRequired();
        builder.Property(x => x.ManageTokenHash)
            .HasColumnName("manage_token_hash")
            .HasColumnType("char(64)")
            .IsRequired();
        builder.Property(x => x.FeedTokenHash)
            .HasColumnName("feed_token_hash")
            .HasColumnType("char(64)")
            .IsRequired();

        builder.HasIndex(x => x.IngestTokenHash).IsUnique();
        builder.HasIndex(x => x.ManageTokenHash).IsUnique();
        builder.HasIndex(x => x.FeedTokenHash).IsUnique();

        builder.Property(x => x.HmacSecretEnc).HasColumnName("hmac_secret_enc").HasColumnType("bytea");

        builder.Property(x => x.Status)
            .HasColumnName("status")
            .HasConversion(
                v => v.ToString().ToLowerInvariant(),
                v => Enum.Parse<EndpointStatus>(v, ignoreCase: true))
            .HasDefaultValue(EndpointStatus.Active)
            .IsRequired();

        builder.Property(x => x.SourcePreset)
            .HasColumnName("source_preset")
            .HasConversion(
                v => v.ToString().ToLowerInvariant(),
                v => Enum.Parse<SourcePreset>(v, ignoreCase: true))
            .HasDefaultValue(SourcePreset.Generic)
            .IsRequired();

        builder.Property(x => x.AllowlistPaths)
            .HasColumnName("allowlist_paths")
            .HasColumnType("jsonb")
            .HasDefaultValueSql("'[]'::jsonb")
            .IsRequired();

        builder.Property(x => x.Threshold)
            .HasColumnName("threshold")
            .HasColumnType("real")
            .HasDefaultValue(0.80f)
            .IsRequired();

        builder.Property(x => x.ReviewFloor)
            .HasColumnName("review_floor")
            .HasColumnType("real")
            .HasDefaultValue(0.45f)
            .IsRequired();

        builder.Property(x => x.MaxAlertsPerMin).HasColumnName("max_alerts_per_min").HasDefaultValue(10).IsRequired();
        builder.Property(x => x.AiProvider).HasColumnName("ai_provider").HasDefaultValue("default").IsRequired();
        builder.Property(x => x.AiModel).HasColumnName("ai_model");
        builder.Property(x => x.AiEndpointUrl).HasColumnName("ai_endpoint_url");
        builder.Property(x => x.AiApiKeyEnc).HasColumnName("ai_api_key_enc").HasColumnType("bytea");
        builder.Property(x => x.ActiveRuleVersion).HasColumnName("active_rule_version").HasDefaultValue(1).IsRequired();
        builder.Property(x => x.ExpiresAt).HasColumnName("expires_at");
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()").IsRequired();

        builder.HasOne(x => x.Account)
            .WithMany(x => x.Endpoints)
            .HasForeignKey(x => x.AccountId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
