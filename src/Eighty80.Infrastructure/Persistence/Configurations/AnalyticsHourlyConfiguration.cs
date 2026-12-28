using Eighty80.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Eighty80.Infrastructure.Persistence.Configurations;

internal sealed class AnalyticsHourlyConfiguration : IEntityTypeConfiguration<AnalyticsHourly>
{
    public void Configure(EntityTypeBuilder<AnalyticsHourly> builder)
    {
        builder.ToTable("analytics_hourly");

        builder.HasKey(x => new { x.EndpointId, x.BucketHour });
        builder.Property(x => x.EndpointId).HasColumnName("endpoint_id").ValueGeneratedNever();
        builder.Property(x => x.BucketHour).HasColumnName("bucket_hour").IsRequired();
        builder.Property(x => x.TotalIn).HasColumnName("total_in").HasDefaultValue(0).IsRequired();
        builder.Property(x => x.ForwardedCnt).HasColumnName("forwarded_cnt").HasDefaultValue(0).IsRequired();
        builder.Property(x => x.ReviewCnt).HasColumnName("review_cnt").HasDefaultValue(0).IsRequired();
        builder.Property(x => x.QuarantinedCnt).HasColumnName("quarantined_cnt").HasDefaultValue(0).IsRequired();
        builder.Property(x => x.UnscoredCnt).HasColumnName("unscored_cnt").HasDefaultValue(0).IsRequired();
        builder.Property(x => x.FailedDeliveries).HasColumnName("failed_deliveries").HasDefaultValue(0).IsRequired();
        builder.Property(x => x.FeedbackFp).HasColumnName("feedback_fp").HasDefaultValue(0).IsRequired();
        builder.Property(x => x.FeedbackFn).HasColumnName("feedback_fn").HasDefaultValue(0).IsRequired();
        builder.Property(x => x.ScoreBuckets)
            .HasColumnName("score_buckets")
            .HasColumnType("integer[]")
            .HasDefaultValueSql("'{0,0,0,0,0,0,0,0,0,0}'::integer[]")
            .IsRequired();
        builder.Property(x => x.DecisionMsSum).HasColumnName("decision_ms_sum").HasDefaultValue(0L).IsRequired();
        builder.Property(x => x.ScoredCnt).HasColumnName("scored_cnt").HasDefaultValue(0).IsRequired();

        builder.HasOne(x => x.Endpoint)
            .WithMany()
            .HasForeignKey(x => x.EndpointId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
