using System.Data.Common;

using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Hookwright.SqlServer.Tests;

internal sealed class NoCountInterceptor : DbConnectionInterceptor
{
    private const string NoCount = "SET NOCOUNT ON";

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        using DbCommand command = connection.CreateCommand();
        command.CommandText = NoCount;
        command.ExecuteNonQuery();
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        await using DbCommand command = connection.CreateCommand();
        command.CommandText = NoCount;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}