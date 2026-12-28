namespace OneSeat.Core.Events;

public class EventSeat
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid EventId { get; set; }
    public Guid SeatId { get; set; }
    public decimal Price { get; set; }
    public string Status { get; set; } = SeatStatus.Available;
}

public static class SeatStatus
{
    public const string Available = "available";
    public const string Held = "held";
    public const string Sold = "sold";
}
