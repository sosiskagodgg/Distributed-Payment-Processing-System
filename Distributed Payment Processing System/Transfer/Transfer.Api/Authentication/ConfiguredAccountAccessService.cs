using Transfer.Application.Common;

namespace Transfer.Api.Authentication;

// Temporary account ownership registry for the educational stand.
// Accounts not explicitly mapped to a user are inaccessible.
public sealed class ConfiguredAccountAccessService : IAccountAccessService
{
    private readonly Dictionary<Guid, Guid> _owners = new();

    public ConfiguredAccountAccessService(IConfiguration configuration)
    {
        foreach (var account in configuration.GetSection("AccountOwners").GetChildren())
        {
            if (!Guid.TryParse(account.Key, out var accountId) || accountId == Guid.Empty ||
                !Guid.TryParse(account.Value, out var ownerId) || ownerId == Guid.Empty)
                throw new InvalidOperationException("AccountOwners requires nonempty account and owner GUIDs.");

            if (!_owners.TryAdd(accountId, ownerId))
                throw new InvalidOperationException("Duplicate account in AccountOwners.");
        }
    }

    public Task<bool> CanAccessAccountAsync(Guid userId, Guid accountId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(userId != Guid.Empty && _owners.TryGetValue(accountId, out var owner) && owner == userId);
    }
}
