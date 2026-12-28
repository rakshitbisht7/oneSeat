namespace OneSeat.Core.Users;

public interface IUserStore
{
    Task<User?> FindByEmailAsync(string email, CancellationToken ct);

    /// <summary>Returns false when the email is already registered.</summary>
    Task<bool> TryAddAsync(User user, CancellationToken ct);
}
