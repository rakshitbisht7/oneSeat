namespace OneSeat.Core.Events;

public class Event
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid VenueId { get; set; }
    public Guid OrganiserId { get; set; }
    public required string Title { get; set; }
    public DateTimeOffset StartsAt { get; set; }
    public string Status { get; set; } = EventStatus.Draft;
    public DateTimeOffset CreatedAt { get; set; }
}

public static class EventStatus
{
    public const string Draft = "draft";
    public const string Published = "published";
}
