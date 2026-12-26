using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Hookwright.SqlServer;

/// <summary>
/// The provider's strategy for trying a failed call again, which also tries again when the
/// session the call was made on is gone.
/// </summary>
/// <remarks>
/// The provider goes by a list of error numbers, and the list leaves out what a session that is
/// gone comes back as: error 596, when it was killed in the middle of a statement, and an error
/// with no number at a severity of 20 or more, which is the client saying that the connection is
/// broken and cannot be recovered, as it does when the connection is lost in the middle of a
/// transaction. Whatever ended the session, the call can be made again on another. An error with
/// a number of its own is left to the provider's list. A server that cannot be found and a
/// certificate that is not trusted have the same severity, and trying those again would only
/// make a host slow to say so.
/// </remarks>
internal sealed class LostConnectionRetryingStrategy : SqlServerRetryingExecutionStrategy
{
    private const int KilledSession = 596;

    private const byte ClosesTheConnection = 20;

    public LostConnectionRetryingStrategy(ExecutionStrategyDependencies dependencies)
        : base(dependencies)
    {

    }

    protected override bool ShouldRetryOn(Exception exception)
    {
        return base.ShouldRetryOn(exception)
            || (exception is SqlException failure && failure.Errors.Cast<SqlError>().Any(SaysTheSessionIsGone));
    }

    private static bool SaysTheSessionIsGone(SqlError error)
    {
        return error.Number == KilledSession || (error.Number == 0 && error.Class >= ClosesTheConnection);
    }
}