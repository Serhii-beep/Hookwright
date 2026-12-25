using System.Data.Common;

using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Hookwright.Sqlite;

/// <summary>
/// Tells SQLite to wait for a busy database itself, on every connection as it opens.
/// </summary>
/// <remarks>
/// The claimer, the writer of results and the publisher are three writers, and SQLite takes
/// one at a time. Left alone, Microsoft.Data.Sqlite tries a busy statement again after a
/// fixed 150 ms sleep. With a busy timeout SQLite's own handler tries again in steps of
/// 1 to 100 ms.
/// </remarks>
internal sealed class BusyTimeoutInterceptor : DbConnectionInterceptor
{
    private const string Pragma = "PRAGMA busy_timeout = 5000";

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        using DbCommand command = connection.CreateCommand();
        command.CommandText = Pragma;
        command.ExecuteNonQuery();
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        DbCommand command = connection.CreateCommand();

        await using (command.ConfigureAwait(false))
        {
            command.CommandText = Pragma;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}