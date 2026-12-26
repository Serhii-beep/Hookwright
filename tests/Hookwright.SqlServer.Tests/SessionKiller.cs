using Hookwright.EntityFrameworkCore;

using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Hookwright.SqlServer.Tests;

internal sealed class SessionKiller : ISaveChangesInterceptor
{
    private int _armed;
    private int _killed;

    public int Killed => Volatile.Read(ref _killed);

    public void KillAtTheNextSave()
    {
        Volatile.Write(ref _armed, 1);
    }

    public async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (eventData.Context is { } context && Interlocked.Exchange(ref _armed, 0) == 1)
        {
            short session = await context.Database.SqlQuery<short>($"SELECT @@SPID AS [Value]").SingleAsync(cancellationToken);
            Task<int> waiting = context.Database.ExecuteSqlAsync($"WAITFOR DELAY '00:00:30'", cancellationToken);

            await KillOnceItWaitsAsync(session, cancellationToken);
            Interlocked.Increment(ref _killed);

            // Throws what SQL Server has for a statement whose session was killed under it.
            await waiting;
        }

        return result;
    }

    private static async Task KillOnceItWaitsAsync(short session, CancellationToken cancellationToken)
    {
        SqlConnectionStringBuilder apart = new((await SqlServerTestServer.StartedAsync()).GetConnectionString())
        {
            Pooling = false
        };

        await using HookwrightDbContext killer = new(
            new DbContextOptionsBuilder<HookwrightDbContext>().UseSqlServer(apart.ConnectionString).Options);

        await killer.Database.ExecuteSqlAsync($"""
            DECLARE @waited int = 0;

            WHILE @waited < 500
                AND NOT EXISTS (SELECT 1 FROM sys.dm_exec_requests WHERE session_id = {session} AND wait_type = N'WAITFOR')
            BEGIN
                WAITFOR DELAY '00:00:00.010';
                SET @waited += 1;
            END

            DECLARE @kill nvarchar(20) = N'KILL ' + CAST({session} AS nvarchar(10));
            EXEC sp_executesql @kill;
            """, cancellationToken);
    }
}