using Hookwright.Store.Conformance;

namespace Hookwright.SqlServer.Tests;

public sealed class SqlServerNoCountDeliveryLeaseStoreConformance : DeliveryLeaseStoreConformance
{
    public SqlServerNoCountDeliveryLeaseStoreConformance()
        : base(new SqlServerStoreHarness(new NoCountInterceptor()))
    {

    }
}