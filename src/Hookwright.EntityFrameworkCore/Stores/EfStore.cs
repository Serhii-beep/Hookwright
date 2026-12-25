using Hookwright.Core.Storage;

using Microsoft.EntityFrameworkCore;

namespace Hookwright.EntityFrameworkCore.Stores;

/// <summary>
/// <see cref="IHookwrightStore"/> over Entity Framework Core, in a context of Hookwright's own.
/// </summary>
/// <remarks>
/// Every session has a context to itself, made from the options the store was given. Two sessions
/// share nothing but the provider's connection pool.
/// </remarks>
public sealed class EfStore : IHookwrightStore
{
    private readonly DbContextOptions<HookwrightDbContext> _options;
    private readonly Func<DbContext, IDeliveryLeaseStore> _leaseStore;

    /// <summary>
    /// Creates the store.
    /// </summary>
    /// <param name="options">What every session's context is made from: the provider, and where its migrations are.</param>
    /// <param name="leaseStore">Makes the provider's lease store over a session's context.</param>
    public EfStore(DbContextOptions<HookwrightDbContext> options, Func<DbContext, IDeliveryLeaseStore> leaseStore)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(leaseStore);

        _options = options;
        _leaseStore = leaseStore;
    }

    /// <inheritdoc />
    public IStoreSession OpenSession()
    {
        return new EfStoreSession(new HookwrightDbContext(_options), _leaseStore);
    }

    /// <inheritdoc />
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        HookwrightDbContext context = new(_options);

        await using (context.ConfigureAwait(false))
        {
            await context.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}