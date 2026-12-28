using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OneSeat.Core.Events;
using OneSeat.Core.Venues;

namespace OneSeat.Infrastructure.Persistence.Configurations;

public class EventSeatConfiguration : IEntityTypeConfiguration<EventSeat>
{
    public void Configure(EntityTypeBuilder<EventSeat> b)
    {
        b.ToTable("event_seats");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        b.Property(x => x.EventId).HasColumnName("event_id").IsRequired();
        b.Property(x => x.SeatId).HasColumnName("seat_id").IsRequired();
        b.Property(x => x.Price).HasColumnName("price").HasPrecision(10, 2);
        b.Property(x => x.Status).HasColumnName("status").HasColumnType("text").IsRequired();
        b.HasIndex(x => new { x.EventId, x.SeatId }).IsUnique();
        b.HasOne<Event>().WithMany().HasForeignKey(x => x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Seat>().WithMany().HasForeignKey(x => x.SeatId).OnDelete(DeleteBehavior.Restrict);
    }
}
