using Hookwright.Store.Conformance;

namespace Hookwright.SqlServer.Tests;

public sealed class SqlServerNoCountRetentionStoreConformance : RetentionStoreConformance
{
    public SqlServerNoCountRetentionStoreConformance()
        : base(new SqlServerStoreHarness(new NoCountInterceptor()))
    {

    }
}