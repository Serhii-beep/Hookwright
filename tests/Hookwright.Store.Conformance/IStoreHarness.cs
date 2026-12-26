using Hookwright.Core.Storage;

namespace Hookwright.Store.Conformance;

public interface IStoreHarness : IAsyncDisposable
{
    Task InitialiseAsync();

    IStoreSession OpenSession();

    IStoreSession OpenSession(TransientFaults faults);
}