namespace OneSeat.Core.Venues;

public class Seat
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid VenueId { get; set; }
    public required string Section { get; set; }
    public required string RowLabel { get; set; }
    public int SeatNumber { get; set; }
}
