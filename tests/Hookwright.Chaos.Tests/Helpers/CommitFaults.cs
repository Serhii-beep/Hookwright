using System.Data.Common;

using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Hookwright.Chaos.Tests.Helpers;

internal sealed class CommitFaults : DbTransactionInterceptor
{
    private int _toLose;
    private int _lost;
    private Action? _afterNext;

    public int Lost => Volatile.Read(ref _lost);

    public void LoseNext(int commits)
    {
        Volatile.Write(ref _toLose, commits);
    }

    public void AfterNext(Action then)
    {
        Volatile.Write(ref _afterNext, then);
    }

    public override ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _toLose) > 0 && Interlocked.Decrement(ref _toLose) >= 0)
        {
            Interlocked.Increment(ref _lost);

            throw new IOException("The connection was dropped before the commit.");
        }

        return ValueTask.FromResult(result);
    }

    public override Task TransactionCommittedAsync(
        DbTransaction transaction,
        TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Exchange(ref _afterNext, null)?.Invoke();

        return Task.CompletedTask;
    }
}