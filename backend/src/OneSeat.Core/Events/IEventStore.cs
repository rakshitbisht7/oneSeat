namespace OneSeat.Core.Events;

public record EventSummary(
    Guid Id, string Title, DateTimeOffset StartsAt, string Status, Guid VenueId, string VenueName, string City);

public record SeatMapEntry(Guid Id, string Section, string Row, int Number, decimal Price, string Status);

public interface IEventStore
{
    Task AddAsync(Event ev, CancellationToken ct);
    Task<Event?> FindAsync(Guid id, CancellationToken ct);
    Task<List<EventSummary>> ListUpcomingAsync(CancellationToken ct);
    Task<List<EventSummary>> ListByOrganiserAsync(Guid organiserId, CancellationToken ct);
    Task<List<SeatMapEntry>> GetSeatMapAsync(Guid eventId, CancellationToken ct);

    /// <summary>Returns false when the event is no longer a draft.</summary>
    Task<bool> TryPublishAsync(Guid eventId, IReadOnlyList<EventSeat> seats, CancellationToken ct);
}
