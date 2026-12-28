using Eighty80.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Eighty80.Infrastructure.Persistence.Configurations;

internal sealed class AccountUsageMonthlyConfiguration : IEntityTypeConfiguration<AccountUsageMonthly>
{
    public void Configure(EntityTypeBuilder<AccountUsageMonthly> builder)
    {
        builder.ToTable("account_usage_monthly");

        builder.HasKey(x => new { x.AccountId, x.MonthStart });
        builder.Property(x => x.AccountId).HasColumnName("account_id").ValueGeneratedNever();
        builder.Property(x => x.MonthStart).HasColumnName("month_start").HasColumnType("date").IsRequired();
        builder.Property(x => x.EventsIngested).HasColumnName("events_ingested").HasDefaultValue(0).IsRequired();

        builder.HasOne(x => x.Account)
            .WithMany(x => x.MonthlyUsages)
            .HasForeignKey(x => x.AccountId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
