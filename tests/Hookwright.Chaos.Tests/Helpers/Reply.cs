namespace Hookwright.Chaos.Tests.Helpers;

internal enum Reply
{
    Accept,
    ServerError,
    Throttle,
    Gone,
    Hang,
    Drop,
    AcceptThenDrop,
    AcceptHalf,
    AcceptSlowly
}