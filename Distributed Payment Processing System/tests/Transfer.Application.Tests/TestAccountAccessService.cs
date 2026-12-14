using Transfer.Application.Common;

namespace Transfer.Application.Tests;

internal sealed class TestCurrentUser : ICurrentUser
{
    public Guid UserId { get; } = Guid.NewGuid();
}

internal sealed class TestAccountAccessService(Guid ownerId, params Guid[] accountIds) : IAccountAccessService
{
    public Task<bool> CanAccessAccountAsync(Guid userId, Guid accountId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(userId == ownerId && accountIds.Contains(accountId));
    }
}
