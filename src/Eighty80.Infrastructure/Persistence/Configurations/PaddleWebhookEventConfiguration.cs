using Eighty80.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Eighty80.Infrastructure.Persistence.Configurations;

internal sealed class PaddleWebhookEventConfiguration : IEntityTypeConfiguration<PaddleWebhookEvent>
{
    public void Configure(EntityTypeBuilder<PaddleWebhookEvent> builder)
    {
        builder.ToTable("paddle_webhook_events");

        builder.HasKey(x => x.EventId);
        builder.Property(x => x.EventId).HasColumnName("event_id").ValueGeneratedNever();
        builder.Property(x => x.EventType).HasColumnName("event_type").IsRequired();
        builder.Property(x => x.OccurredAt).HasColumnName("occurred_at").IsRequired();
        builder.Property(x => x.ProcessedAt).HasColumnName("processed_at").HasDefaultValueSql("now()").IsRequired();
    }
}
