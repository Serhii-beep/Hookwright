using System.Data.Common;

using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Hookwright.SqlServer;

/// <summary>
/// Has SQL Server say how many rows a statement changed, whatever the connection is set to.
/// </summary>
/// <remarks>
/// The store reads those counts: how many results were still under their lease, how many leases
/// lapsed, whether a pass of pruning found anything. A server or a connection set to
/// <c>NOCOUNT ON</c> reports none, and every one of them then reads minus one. So the setting is
/// put back in front of each statement whose count is read, and of no other.
/// </remarks>
internal sealed class RowCountInterceptor : DbCommandInterceptor
{
    private const string Counting = "SET NOCOUNT OFF;\n";

    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result)
    {
        Count(command, eventData);

        return result;
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Count(command, eventData);

        return ValueTask.FromResult(result);
    }

    private static void Count(DbCommand command, CommandEventData eventData)
    {
        if (eventData.CommandSource is CommandSource.ExecuteSqlRaw or CommandSource.ExecuteUpdate or CommandSource.ExecuteDelete)
        {
            command.CommandText = Counting + command.CommandText;
        }
    }
}