namespace OneSeat.Core.Venues;

public class Venue
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OrganiserId { get; set; }
    public required string Name { get; set; }
    public required string City { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
