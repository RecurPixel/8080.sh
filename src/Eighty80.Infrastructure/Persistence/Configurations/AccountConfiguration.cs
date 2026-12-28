using Eighty80.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Eighty80.Infrastructure.Persistence.Configurations;

internal sealed class AccountConfiguration : IEntityTypeConfiguration<Account>
{
    public void Configure(EntityTypeBuilder<Account> builder)
    {
        builder.ToTable("accounts");

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(x => x.Email).HasColumnName("email").IsRequired();
        builder.Property(x => x.PlanTier).HasColumnName("plan_tier").HasDefaultValue("free").IsRequired();
        builder.Property(x => x.PaddleCustomerId).HasColumnName("paddle_customer_id");
        builder.Property(x => x.PaddleSubId).HasColumnName("paddle_sub_id");
        builder.Property(x => x.PaddleLastOccurredAt).HasColumnName("paddle_last_occurred_at");
        builder.Property(x => x.MonthlyQuota).HasColumnName("monthly_quota").HasDefaultValue(500).IsRequired();
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()").IsRequired();
    }
}
