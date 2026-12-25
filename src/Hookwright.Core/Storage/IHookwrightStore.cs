namespace Hookwright.Core.Storage;

/// <summary>
/// Where Hookwright keeps its state. A provider package supplies one, and everything
/// else reaches storage through the sessions it opens.
/// </summary>
public interface IHookwrightStore
{
    /// <summary>
    /// Opens a unit of work. The caller should dispose it.
    /// </summary>
    /// <returns></returns>
    IStoreSession OpenSession();

    /// <summary>
    /// Brings the store's schema up to date, creating it where there is none.
    /// </summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    Task MigrateAsync(CancellationToken cancellationToken);
}