using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OneSeat.Core.Events;
using OneSeat.Core.Users;
using OneSeat.Core.Venues;

namespace OneSeat.Infrastructure.Persistence.Configurations;

public class EventConfiguration : IEntityTypeConfiguration<Event>
{
    public void Configure(EntityTypeBuilder<Event> b)
    {
        b.ToTable("events");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        b.Property(x => x.VenueId).HasColumnName("venue_id").IsRequired();
        b.Property(x => x.OrganiserId).HasColumnName("organiser_id").IsRequired();
        b.Property(x => x.Title).HasColumnName("title").HasColumnType("text").IsRequired();
        b.Property(x => x.StartsAt).HasColumnName("starts_at").HasColumnType("timestamptz").IsRequired();
        b.Property(x => x.Status).HasColumnName("status").HasColumnType("text").IsRequired();
        b.Property(x => x.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz").HasDefaultValueSql("now()");
        b.HasOne<Venue>().WithMany().HasForeignKey(x => x.VenueId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<User>().WithMany().HasForeignKey(x => x.OrganiserId).OnDelete(DeleteBehavior.Restrict);
    }
}
