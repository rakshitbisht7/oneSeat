using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OneSeat.Core.Events;
using OneSeat.Core.Users;
using OneSeat.Core.Venues;
using OneSeat.Infrastructure.Persistence;

namespace OneSeat.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddOneSeat(this IServiceCollection services, string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("ConnectionStrings:Default is missing.");

        services.AddDbContext<AppDbContext>(o => o
            .UseNpgsql(connectionString));

        services.AddScoped<IUserStore, UserStore>();
        services.AddScoped<IVenueStore, VenueStore>();
        services.AddScoped<IEventStore, EventStore>();
        return services;
    }
}
