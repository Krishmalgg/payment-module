using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using PaymentModule.Domain.Common;
using PaymentModule.Domain.Entities;

namespace PaymentModule.Infrastructure.Persistence.Configurations;

public class StoredCardConfiguration : IEntityTypeConfiguration<StoredCard>
{
    internal const string SingleDefaultIndexName = "IX_StoredCards_CustomerRef_SingleDefault";

    public void Configure(EntityTypeBuilder<StoredCard> builder)
    {
        builder.ToTable("StoredCards");

        builder.HasKey(t => t.Id);

        // The caller's own customer id: any string (was a uuid "UserId" before 2.0.0).
        builder.Property(t => t.CustomerRef)
            .HasMaxLength(CustomerReference.MaxLength)
            .IsRequired();

        builder.Property(t => t.OrderId)
            .HasMaxLength(50)
            .IsRequired();

        builder.Property(t => t.Provider)
            .HasMaxLength(50)
            .IsRequired();

        builder.HasIndex(t => new { t.CustomerRef, t.Provider });

        builder.Property(t => t.CardHolderName)
            .HasMaxLength(255);

        builder.Property(t => t.CardNo)
            .HasMaxLength(255);

        builder.Property(t => t.CardExpiry)
            .HasMaxLength(10);

        builder.Property(t => t.CustomerToken)
            .HasMaxLength(500);

        builder.Property(t => t.CardType)
            .HasMaxLength(100);

        builder.Property(t => t.Status)
            .HasMaxLength(20)
            .IsRequired();

        builder.Property(t => t.IsDefault)
            .IsRequired();

        builder.Property(t => t.DeletedAt);

        builder.Property(t => t.ReplacedByCardId);

        // At most one default card per customer among ACTIVE cards. Deleted / replaced cards
        // have IsDefault cleared, and the filter keeps them out even if one were left set.
        builder.HasIndex(t => t.CustomerRef)
            .HasDatabaseName(SingleDefaultIndexName)
            .IsUnique()
            .HasFilter(@"""IsDefault"" AND ""Status"" = 'ACTIVE'");

        // Card-setup lookups and webhook activation find the card by its setup order id.
        builder.HasIndex(t => t.OrderId);

        // "Did this setup replace an older card?"
        builder.HasIndex(t => t.ReplacedByCardId);

        builder.Property(t => t.CreatedAt)
            .IsRequired();

        builder.Property(t => t.UpdatedAt);
    }
}
