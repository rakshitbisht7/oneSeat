using Microsoft.EntityFrameworkCore;
using OneSeat.Core.Venues;

namespace OneSeat.Infrastructure.Persistence;

public class VenueStore(AppDbContext db) : IVenueStore
{
    public async Task AddAsync(Venue venue, IReadOnlyList<Seat> seats, CancellationToken ct)
    {
        db.Venues.Add(venue);
        db.Seats.AddRange(seats);
        await db.SaveChangesAsync(ct);
    }

    public Task<Venue?> FindAsync(Guid id, CancellationToken ct) =>
        db.Venues.AsNoTracking().SingleOrDefaultAsync(v => v.Id == id, ct);

    public Task<List<Seat>> ListSeatsAsync(Guid venueId, CancellationToken ct) =>
        db.Seats.AsNoTracking()
            .Where(s => s.VenueId == venueId)
            .OrderBy(s => s.Section).ThenBy(s => s.RowLabel).ThenBy(s => s.SeatNumber)
            .ToListAsync(ct);

    public async Task<List<VenueSummary>> ListByOrganiserAsync(Guid organiserId, CancellationToken ct)
    {
        var venues = await db.Venues.AsNoTracking()
            .Where(v => v.OrganiserId == organiserId)
            .OrderBy(v => v.Name)
            .ToListAsync(ct);

        if (venues.Count == 0)
            return [];

        var venueIds = venues.Select(v => v.Id).ToList();
        var seatGroups = await db.Seats.AsNoTracking()
            .Where(s => venueIds.Contains(s.VenueId))
            .GroupBy(s => s.VenueId)
            .Select(g => new
            {
                VenueId = g.Key,
                Sections = g.Select(s => s.Section).Distinct().OrderBy(s => s).ToList(),
                SeatCount = g.Count()
            })
            .ToDictionaryAsync(x => x.VenueId, ct);

        return venues
            .Select(v =>
            {
                var info = seatGroups.GetValueOrDefault(v.Id);
                return new VenueSummary(
                    v.Id,
                    v.Name,
                    v.City,
                    info?.Sections ?? [],
                    info?.SeatCount ?? 0);
            })
            .ToList();
    }
}
