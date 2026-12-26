using System.Data.Common;

using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Hookwright.Store.Conformance;

public sealed class TransientFaults : DbTransactionInterceptor, ISaveChangesInterceptor
{
    private int _save;
    private int _commit;
    private int _answer;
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