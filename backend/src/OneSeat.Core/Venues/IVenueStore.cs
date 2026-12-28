namespace OneSeat.Core.Venues;

public record VenueSummary(Guid Id, string Name, string City, IReadOnlyList<string> Sections, int SeatCount);

public interface IVenueStore
{
    Task AddAsync(Venue venue, IReadOnlyList<Seat> seats, CancellationToken ct);
    Task<Venue?> FindAsync(Guid id, CancellationToken ct);
    Task<List<Seat>> ListSeatsAsync(Guid venueId, CancellationToken ct);
    Task<List<VenueSummary>> ListByOrganiserAsync(Guid organiserId, CancellationToken ct);
}
