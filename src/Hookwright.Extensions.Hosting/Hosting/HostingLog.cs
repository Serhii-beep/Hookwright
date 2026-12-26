using Microsoft.Extensions.Logging;

namespace Hookwright.Hosting;

internal static partial class HostingLog
{
    [LoggerMessage(EventId = 50, Level = LogLevel.Information, Message = "Bringing the store's schema up to date")]
    public static partial void Migrating(ILogger logger);

    [LoggerMessage(EventId = 51, Level = LogLevel.Information, Message = "The store's schema is up to date")]
    public static partial void Migrated(ILogger logger);

    [LoggerMessage(EventId = 56, Level = LogLevel.Warning, Message = "The store's schema is still being brought up to date after {Seconds} s. Another instance may be migrating, or the database may not be answering. On SQLite, a process that was killed while it migrated leaves a row in __EFMigrationsLock, and a start waits for that row until it is deleted")]
    public static partial void StillMigrating(ILogger logger, double seconds);

    [LoggerMessage(EventId = 52, Level = LogLevel.Information, Message = "Delivering as {WorkerId}")]
    public static partial void Delivering(ILogger logger, string workerId);

    [LoggerMessage(EventId = 53, Level = LogLevel.Information, Message = "Delivery is off on this instance. It delivers nothing and leaves what is published to the others")]
    public static partial void DeliveryDisabled(ILogger logger);

    [LoggerMessage(EventId = 54, Level = LogLevel.Information, Message = "{WorkerId} has stopped delivering")]
    public static partial void Stopped(ILogger logger, string workerId);

    [LoggerMessage(EventId = 55, Level = LogLevel.Critical, Message = "{WorkerId} has stopped delivering because a part of it failed. This instance delivers nothing more until it is restarted")]
    public static partial void Failed(ILogger logger, Exception exception, string workerId);
}