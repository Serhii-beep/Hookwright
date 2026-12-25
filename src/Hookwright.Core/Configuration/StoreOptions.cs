using Hookwright.Core.Storage;

namespace Hookwright.Core.Configuration;

/// <summary>
/// Where Hookwright keeps its state.
/// </summary>
public sealed class StoreOptions
{
    /// <summary>
    /// Makes the store from the host's services. A provider package sets it, through
    /// <c>UseSqlite</c>, <c>UseNpgsql</c> or <c>UseSqlServer</c>.
    /// </summary>
    public Func<IServiceProvider, IHookwrightStore>? Factory { get; set; }

    /// <summary>
    /// Whether the store's schema is brought up to date as the host starts. Default
    /// <see langword="true"/>. A host that applies migrations as part of its deployment
    /// turns it off.
    /// </summary>
    public bool MigrateOnStartup { get; set; } = true;

    /// <summary>
    /// Collects every configuration problem.
    /// </summary>
    /// <returns>The problems found, empty when the configuration is usable.</returns>
    public IReadOnlyList<string> Validate()
    {
        OptionsValidator validator = new();

        validator.Require(
            Factory is not null,
            "No store is configured. Choose one where Hookwright is added, with UseSqlite, UseNpgsql or UseSqlServer.");

        return validator.Errors;
    }
}