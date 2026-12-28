using Microsoft.EntityFrameworkCore;
using OneSeat.Core.Events;

namespace OneSeat.Infrastructure.Persistence;

public class EventStore(AppDbContext db) : IEventStore
{
    public async Task AddAsync(Event ev, CancellationToken ct)
    {
        db.Events.Add(ev);
        await db.SaveChangesAsync(ct);
    }

    public Task<Event?> FindAsync(Guid id, CancellationToken ct) =>
        db.Events.AsNoTracking().SingleOrDefaultAsync(e => e.Id == id, ct);

    public Task<List<EventSummary>> ListUpcomingAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        return (from e in db.Events.AsNoTracking()
                join v in db.Venues.AsNoTracking() on e.VenueId equals v.Id
                where e.Status == EventStatus.Published && e.StartsAt > now
                orderby e.StartsAt
                select new EventSummary(e.Id, e.Title, e.StartsAt, e.Status, v.Id, v.Name, v.City))
            .ToListAsync(ct);
    }

    public Task<List<EventSummary>> ListByOrganiserAsync(Guid organiserId, CancellationToken ct) =>
        (from e in db.Events.AsNoTracking()
         join v in db.Venues.AsNoTracking() on e.VenueId equals v.Id
         where e.OrganiserId == organiserId
         orderby e.StartsAt
         select new EventSummary(e.Id, e.Title, e.StartsAt, e.Status, v.Id, v.Name, v.City))
            .ToListAsync(ct);

    public Task<List<SeatMapEntry>> GetSeatMapAsync(Guid eventId, CancellationToken ct) =>
        (from es in db.EventSeats.AsNoTracking()
         join s in db.Seats.AsNoTracking() on es.SeatId equals s.Id
         where es.EventId == eventId
         orderby s.Section, s.RowLabel, s.SeatNumber
         select new SeatMapEntry(es.Id, s.Section, s.RowLabel, s.SeatNumber, es.Price, es.Status))
            .ToListAsync(ct);

    public async Task<bool> TryPublishAsync(Guid eventId, IReadOnlyList<EventSeat> seats, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // The status check is part of the UPDATE, so two publish requests can't both succeed.
        var updated = await db.Events
            .Where(e => e.Id == eventId && e.Status == EventStatus.Draft)
            .ExecuteUpdateAsync(set => set.SetProperty(e => e.Status, EventStatus.Published), ct);
        if (updated == 0)
            return false;

        db.EventSeats.AddRange(seats);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }
}
