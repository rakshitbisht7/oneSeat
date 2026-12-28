using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OneSeat.Core.Venues;

namespace OneSeat.Infrastructure.Persistence.Configurations;

public class SeatConfiguration : IEntityTypeConfiguration<Seat>
{
    public void Configure(EntityTypeBuilder<Seat> b)
    {
        b.ToTable("seats");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        b.Property(x => x.VenueId).HasColumnName("venue_id").IsRequired();
        b.Property(x => x.Section).HasColumnName("section").HasColumnType("text").IsRequired();
        b.Property(x => x.RowLabel).HasColumnName("row_label").HasColumnType("text").IsRequired();
        b.Property(x => x.SeatNumber).HasColumnName("seat_number").IsRequired();
        b.HasIndex(x => new { x.VenueId, x.Section, x.RowLabel, x.SeatNumber }).IsUnique();
        b.HasOne<Venue>().WithMany().HasForeignKey(x => x.VenueId).OnDelete(DeleteBehavior.Restrict);
    }
}
