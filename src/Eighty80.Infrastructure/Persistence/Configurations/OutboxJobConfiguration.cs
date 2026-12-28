using Eighty80.Domain.Entities;
using Eighty80.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Eighty80.Infrastructure.Persistence.Configurations;

internal sealed class OutboxJobConfiguration : IEntityTypeConfiguration<OutboxJob>
{
    public void Configure(EntityTypeBuilder<OutboxJob> builder)
    {
        builder.ToTable("outbox_jobs", t =>
        {
            t.HasCheckConstraint(
                "ck_outbox_jobs_type",
                "job_type IN ('score_event','deliver_notification','burst_digest','paddle_sync')");
            t.HasCheckConstraint(
                "ck_outbox_jobs_status",
                "status IN ('queued','processing','done','dlq')");
        });

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(x => x.DeliveryId).HasColumnName("delivery_id").IsRequired();

        builder.Property(x => x.JobType)
            .HasColumnName("job_type")
            .HasConversion(
                v => ToSnakeCase(v),
                v => FromJobTypeSnakeCase(v))
            .IsRequired();

        builder.Property(x => x.EndpointId).HasColumnName("endpoint_id");
        builder.Property(x => x.EventId).HasColumnName("event_id");
        builder.Property(x => x.DestinationId).HasColumnName("destination_id");

        builder.Property(x => x.Status)
            .HasColumnName("status")
            .HasConversion(
                v => v.ToString().ToLowerInvariant(),
                v => Enum.Parse<OutboxStatus>(v, ignoreCase: true))
            .HasDefaultValue(OutboxStatus.Queued)
            .IsRequired();

        builder.Property(x => x.Attempts).HasColumnName("attempts").HasDefaultValue(0).IsRequired();
        builder.Property(x => x.MaxAttempts).HasColumnName("max_attempts").HasDefaultValue(5).IsRequired();
        builder.Property(x => x.NextRunAt).HasColumnName("next_run_at").HasDefaultValueSql("now()").IsRequired();
        builder.Property(x => x.LockedUntil).HasColumnName("locked_until");
        builder.Property(x => x.LastError).HasColumnName("last_error");
        builder.Property(x => x.LastHttpCode).HasColumnName("last_http_code");
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()").IsRequired();

        builder.HasIndex(x => x.NextRunAt)
            .HasDatabaseName("ix_outbox_poll")
            .HasFilter("status = 'queued'");

        builder.HasIndex(x => x.EventId)
            .HasDatabaseName("ux_outbox_score")
            .IsUnique()
            .HasFilter("job_type = 'score_event'");

        builder.HasIndex(x => new { x.EventId, x.DestinationId })
            .HasDatabaseName("ux_outbox_deliver")
            .IsUnique()
            .HasFilter("job_type = 'deliver_notification'");

        builder.HasOne<Endpoint>()
            .WithMany()
            .HasForeignKey(x => x.EndpointId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne<WebhookEvent>()
            .WithMany()
            .HasForeignKey(x => x.EventId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne<Destination>()
            .WithMany()
            .HasForeignKey(x => x.DestinationId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.Cascade);
    }

    private static string ToSnakeCase(OutboxJobType jobType) => jobType switch
    {
        OutboxJobType.ScoreEvent => "score_event",
        OutboxJobType.DeliverNotification => "deliver_notification",
        OutboxJobType.BurstDigest => "burst_digest",
        OutboxJobType.PaddleSync => "paddle_sync",
        _ => throw new ArgumentOutOfRangeException(nameof(jobType), jobType, null)
    };

    private static OutboxJobType FromJobTypeSnakeCase(string value) => value switch
    {
        "score_event" => OutboxJobType.ScoreEvent,
        "deliver_notification" => OutboxJobType.DeliverNotification,
        "burst_digest" => OutboxJobType.BurstDigest,
        "paddle_sync" => OutboxJobType.PaddleSync,
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
    };
}
