using System.Data.Common;

using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Hookwright.Store.Conformance;

public sealed class TransientFaults : DbTransactionInterceptor, ISaveChangesInterceptor, IDbCommandInterceptor
{
    private int _save;
    private int _commit;
    private int _answer;
    private int _afterCommit;
    private int _statement;
    private int _read;
    private int _thrown;
    private int _savepoints;

    public int Thrown => Volatile.Read(ref _thrown);

    public int Savepoints => Volatile.Read(ref _savepoints);

    public void FailNextSave()
    {
        Volatile.Write(ref _save, 1);
    }

    public void FailNextCommit()
    {
        Volatile.Write(ref _commit, 1);
    }

    public void LoseNextCommitAnswer()
    {
        Volatile.Write(ref _answer, 1);
    }

    public void FailNextStatement()
    {
        Volatile.Write(ref _statement, 1);
    }

    public void FailTheStatementAfterTheNextCommit()
    {
        Volatile.Write(ref _afterCommit, 1);
    }

    public void FailNextRead()
    {
        Volatile.Write(ref _read, 1);
    }

    public ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        ThrowIf(ref _read, "The connection was lost under a query.");

        return ValueTask.FromResult(result);
    }

    public ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (eventData.CommandSource == CommandSource.ExecuteSqlRaw)
        {
            ThrowIf(ref _statement, "The connection was lost under a statement the provider wrote out.");
        }

        return ValueTask.FromResult(result);
    }

    public ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        ThrowIf(ref _save, "The connection was lost while the batch was being written.");

        return ValueTask.FromResult(result);
    }

    public override ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default)
    {
        ThrowIf(ref _commit, "The connection was lost before the commit reached the database.");

        return ValueTask.FromResult(result);
    }

    public override Task CreatedSavepointAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _savepoints);

        return Task.CompletedTask;
    }

    public override Task TransactionCommittedAsync(
        DbTransaction transaction,
        TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        ThrowIf(ref _answer, "The commit reached the database and its answer never came back.");

        if (Interlocked.Exchange(ref _afterCommit, 0) == 1)
        {
            Volatile.Write(ref _statement, 1);
        }

        return Task.CompletedTask;
    }

    private void ThrowIf(ref int armed, string what)
    {
        if (Interlocked.Exchange(ref armed, 0) == 1)
        {
            Interlocked.Increment(ref _thrown);

            throw new TimeoutException(what);
        }
    }
}