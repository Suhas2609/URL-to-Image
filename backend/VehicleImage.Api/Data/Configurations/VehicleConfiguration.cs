using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using VehicleImage.Api.Entities;

namespace VehicleImage.Api.Data.Configurations;

public class VehicleConfiguration : IEntityTypeConfiguration<Vehicle>
{
    public void Configure(EntityTypeBuilder<Vehicle> builder)
    {
        builder.ToTable("Vehicles", t =>
        {
            t.HasCheckConstraint("CK_Vehicles_Year", "[Year] >= 1886 AND [Year] <= 2100");
        });

        builder.HasKey(v => v.Id);

        builder.Property(v => v.Make)
            .IsRequired()
            .HasMaxLength(100);

        builder.Property(v => v.Model)
            .IsRequired()
            .HasMaxLength(100);

        builder.Property(v => v.Variant)
            .IsRequired(false)
            .HasMaxLength(150);

        builder.Property(v => v.Year)
            .IsRequired();

        builder.Property(v => v.VinOrStockNumber)
            .IsRequired(false)
            .HasMaxLength(100);

        builder.HasIndex(v => v.VinOrStockNumber);

        builder.Property(v => v.KmRan)
            .IsRequired(false);

        builder.Property(v => v.FuelType)
            .IsRequired(false)
            .HasMaxLength(50);

        builder.Property(v => v.Transmission)
            .IsRequired(false)
            .HasMaxLength(50);

        builder.Property(v => v.AskingPrice)
            .IsRequired(false)
            .HasPrecision(18, 2);

        builder.Property(v => v.Description)
            .IsRequired(false);

        builder.Property(v => v.MetadataJson)
            .IsRequired(false);

        builder.Property(v => v.CreatedAt)
            .IsRequired()
            .HasDefaultValueSql("SYSUTCDATETIME()");

        builder.Property(v => v.UpdatedAt)
            .IsRequired()
            .HasDefaultValueSql("SYSUTCDATETIME()");

        builder.HasMany(v => v.Images)
            .WithOne(image => image.Vehicle)
            .HasForeignKey(image => image.VehicleId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
