using System.Diagnostics;

namespace Hookwright.Chaos.Tests.Helpers;

internal sealed class Arrival
{
    private long _finishedAt;
    private long _wallFinishedAt;

    public required string EventId { get; init; }

    public required string? Partition { get; init; }

    public required int Index { get; init; }

    public required int Seen { get; init; }

    public required int Sequence { get; init; }

    public required bool Signed { get; init; }

    public required long ArrivedAt { get; init; }

    public required long WallArrivedAt { get; init; }

    public Reply Reply { get; set; }

    public long FinishedAt => Volatile.Read(ref _finishedAt) is > 0 and long finished ? finished : long.MaxValue;

    public long WallFinishedAt => Volatile.Read(ref _wallFinishedAt) is > 0 and long finished ? finished : long.MaxValue;

    public bool Accepted => Reply is Reply.Accept or Reply.AcceptThenDrop or Reply.AcceptHalf or Reply.AcceptSlowly;

    public bool Failed => Reply is Reply.ServerError or Reply.Throttle or Reply.Hang or Reply.Drop;

    public bool MayBeRepeated => Failed || Reply is Reply.AcceptThenDrop or Reply.AcceptHalf;

    public void Finish()
    {
        long wall = TimeProvider.System.GetUtcNow().UtcTicks;

        if (Interlocked.CompareExchange(ref _finishedAt, Stopwatch.GetTimestamp(), 0) == 0)
        {
            Volatile.Write(ref _wallFinishedAt, wall);
        }
    }
}