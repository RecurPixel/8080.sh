using Eighty80.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Eighty80.Infrastructure.Persistence.Configurations;

internal sealed class EventPayloadConfiguration : IEntityTypeConfiguration<EventPayload>
{
    public void Configure(EntityTypeBuilder<EventPayload> builder)
    {
        builder.ToTable("event_payloads");

        builder.HasKey(x => new { x.EventId, x.ReceivedAt });
        builder.Property(x => x.EventId).HasColumnName("event_id").ValueGeneratedNever();
        builder.Property(x => x.ReceivedAt).HasColumnName("received_at").IsRequired();
        builder.Property(x => x.CleanedPayload).HasColumnName("cleaned_payload").HasColumnType("jsonb").IsRequired();
    }
}
