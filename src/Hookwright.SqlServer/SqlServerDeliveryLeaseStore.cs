using System.Data.SqlTypes;
using System.Text.Json;

using Hookwright.Core.Deliveries;
using Hookwright.Core.Storage;
using Hookwright.EntityFrameworkCore.Stores;

using Microsoft.EntityFrameworkCore;

namespace Hookwright.SqlServer;

/// <summary>
/// The SQL Server claim.
/// </summary>
/// <remarks>
/// <para>
/// The two indexes over partitions each cover a delivery only while it is in certain states, and
/// SQL Server uses such an index only where it can read those states in the statement. So the
/// statements that rely on them name the states by number: 0 is pending, 1 in flight and 6
/// blocked.
/// </para>
/// <para>
/// Looking for the oldest unfinished delivery of a partition passes over a row another
/// transaction holds, rather than wait for it. A delivery still being published is not there
/// yet, and one whose result is being written has had its turn.
/// </para>
/// </remarks>
public sealed class SqlServerDeliveryLeaseStore : EfDeliveryLeaseStore
{
    private static readonly IComparer<Guid> ServerOrder = Comparer<Guid>.Create(
        (left, right) => new SqlGuid(left).CompareTo(new SqlGuid(right)));

    /// <summary>
    /// Creates the store.
    /// </summary>
    public SqlServerDeliveryLeaseStore(DbContext context)
        : base(context)
    {

    }

    /// <inheritdoc />
    protected override IComparer<Guid> EndpointOrder => ServerOrder;

    /// <inheritdoc />
    public override async Task<int> UnblockAsync(CancellationToken cancellationToken)
    {
        return await Context.Database
            .ExecuteSqlAsync($"""
                UPDATE blocked
                SET state = {(short)DeliveryState.Pending}
                FROM hookwright_deliveries AS blocked WITH (READPAST, ROWLOCK)
                WHERE blocked.state = {(short)DeliveryState.Blocked}
                    AND blocked.id = (
                        SELECT TOP (1) first.id
                        FROM hookwright_deliveries AS first WITH (READPAST)
                        WHERE first.endpoint_id = blocked.endpoint_id
                            AND first.partition_key = blocked.partition_key
                            AND first.state IN (0, 1, 6)
                        ORDER BY first.created_at, first.id)
                """, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async Task<IReadOnlyList<TakenDelivery>> TakeAsync(
        string leaseOwner,
        int count,
        DateTimeOffset now,
        DateTimeOffset leaseExpiresAt,
        ClaimRound round,
        Guid after,
        Guid upTo,
        CancellationToken cancellationToken)
    {
        string limits = JsonSerializer.Serialize(
            round.Limits.Select(limit => new { Endpoint = limit.Key.Value, Most = limit.Value }));

        return await Context.Database
            .SqlQuery<TakenDelivery>($"""
                WITH lane AS (
                    SELECT first.endpoint_id, first.next_attempt_at
                    FROM (
                        SELECT TOP (1) d.endpoint_id, d.next_attempt_at
                        FROM hookwright_deliveries AS d WITH (READPAST)
                        WHERE d.state = {(short)DeliveryState.Pending}
                            AND d.endpoint_id > {after}
                            AND d.endpoint_id <= {upTo}
                        ORDER BY d.endpoint_id, d.next_attempt_at) AS first
                    UNION ALL
                    SELECT following.endpoint_id, following.next_attempt_at
                    FROM (
                        SELECT d.endpoint_id, d.next_attempt_at,
                            ROW_NUMBER() OVER (ORDER BY d.endpoint_id, d.next_attempt_at) AS position
                        FROM lane
                        INNER JOIN hookwright_deliveries AS d WITH (READPAST)
                            ON d.state = {(short)DeliveryState.Pending}
                            AND d.endpoint_id > lane.endpoint_id
                            AND d.endpoint_id <= {upTo}) AS following
                    WHERE following.position = 1),
                due AS (
                    SELECT TOP ({count}) taken.id, taken.blocked
                    FROM lane
                    OUTER APPLY (
                        SELECT TOP (1) limited.most
                        FROM OPENJSON({limits})
                            WITH (endpoint_id uniqueidentifier '$.Endpoint', most int '$.Most') AS limited
                        WHERE limited.endpoint_id = lane.endpoint_id) AS share
                    CROSS APPLY (
                        SELECT TOP (COALESCE(share.most, {round.PerEndpoint})) d.id,
                            CASE WHEN d.partition_key IS NOT NULL AND d.id <> (
                                SELECT TOP (1) first.id
                                FROM hookwright_deliveries AS first WITH (READPAST)
                                WHERE first.endpoint_id = d.endpoint_id
                                    AND first.partition_key = d.partition_key
                                    AND first.state IN (0, 1, 6)
                                ORDER BY first.created_at, first.id) THEN 1 ELSE 0 END AS blocked
                        FROM hookwright_deliveries AS d WITH (READPAST, UPDLOCK, ROWLOCK)
                        WHERE d.state = {(short)DeliveryState.Pending}
                            AND d.endpoint_id = lane.endpoint_id
                            AND d.next_attempt_at <= {now}
                        ORDER BY d.next_attempt_at) AS taken
                    WHERE lane.next_attempt_at <= {now})
                UPDATE d
                SET state = CASE WHEN due.blocked = 1 THEN {(short)DeliveryState.Blocked} ELSE {(short)DeliveryState.InFlight} END,
                    lease_owner = CASE WHEN due.blocked = 1 THEN NULL ELSE {leaseOwner} END,
                    lease_expires_at = CASE WHEN due.blocked = 1 THEN NULL ELSE {leaseExpiresAt} END,
                    attempt_count = d.attempt_count + 1 - due.blocked
                OUTPUT inserted.id AS [Id], inserted.endpoint_id AS [EndpointId], CAST(due.blocked AS bit) AS [Blocked]
                FROM hookwright_deliveries AS d
                INNER JOIN due ON d.id = due.id
                OPTION (MAXRECURSION 0)
                """)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async Task BlockBehindAsync(IReadOnlyList<Guid> blocked, CancellationToken cancellationToken)
    {
        string ids = JsonSerializer.Serialize(blocked);

        await Context.Database
            .ExecuteSqlAsync($"""
                UPDATE waiting
                SET state = {(short)DeliveryState.Blocked}
                FROM hookwright_deliveries AS waiting WITH (READPAST, ROWLOCK)
                WHERE waiting.state = 0
                    AND waiting.id IN (
                        SELECT TOP ({BlockedAtOnce}) behind.id
                        FROM OPENJSON({ids}) WITH (id uniqueidentifier '$') AS listed
                        INNER JOIN hookwright_deliveries AS known WITH (NOLOCK) ON known.id = listed.id
                        INNER JOIN hookwright_deliveries AS behind WITH (READPAST)
                            ON behind.endpoint_id = known.endpoint_id
                            AND behind.partition_key = known.partition_key
                            AND behind.created_at > known.created_at
                        WHERE behind.state = 0
                            AND behind.partition_key IS NOT NULL)
                """, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async Task<int> UnblockNextAsync(IReadOnlyList<Guid> known, CancellationToken cancellationToken)
    {
        string ids = JsonSerializer.Serialize(known);

        return await Context.Database
            .ExecuteSqlAsync($"""
                DECLARE @ids nvarchar(max) = {ids};
                DECLARE @at int = 0;
                DECLARE @count int = (SELECT COUNT(*) FROM OPENJSON(@ids));
                DECLARE @endpoint uniqueidentifier;
                DECLARE @partition nvarchar(200);
                DECLARE @next uniqueidentifier;

                WHILE @at < @count
                BEGIN
                    SELECT @endpoint = known.endpoint_id, @partition = known.partition_key
                    FROM OPENJSON(@ids) AS listed
                    INNER JOIN hookwright_deliveries AS known WITH (NOLOCK)
                        ON known.id = CAST(listed.value AS uniqueidentifier)
                    WHERE listed.[key] = @at;

                    SET @next = (
                        SELECT TOP (1) first.id
                        FROM hookwright_deliveries AS first WITH (READPAST)
                        WHERE first.endpoint_id = @endpoint
                            AND first.partition_key = @partition
                            AND first.state IN (0, 1, 6)
                        ORDER BY first.created_at, first.id);

                    UPDATE hookwright_deliveries
                    SET state = {(short)DeliveryState.Pending}
                    WHERE id = @next AND state = {(short)DeliveryState.Blocked};

                    SET @at += 1;
                END
                """, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async Task<int> UpdateDeliveriesAsync(
        string leaseOwner,
        IReadOnlyList<DeliveryCompletion> completions,
        CancellationToken cancellationToken)
    {
        string batch = JsonSerializer.Serialize(completions.Select(completion => new
        {
            Id = completion.DeliveryId.Value,
            State = (short)completion.State,
            completion.NextAttemptAt,
            completion.CompletedAt,
            AttemptsGivenBack = completion.GivesBackAttempt ? 1 : 0
        }));

        return await Context.Database
            .ExecuteSqlAsync($"""
                UPDATE d
                SET state = v.state,
                    next_attempt_at = COALESCE(v.next_attempt_at, d.next_attempt_at),
                    completed_at = v.completed_at,
                    lease_owner = NULL,
                    lease_expires_at = NULL,
                    attempt_count = d.attempt_count - v.attempts_given_back
                FROM hookwright_deliveries AS d
                INNER JOIN OPENJSON({batch})
                    WITH (
                        id uniqueidentifier '$.Id',
                        state smallint '$.State',
                        next_attempt_at datetimeoffset '$.NextAttemptAt',
                        completed_at datetimeoffset '$.CompletedAt',
                        attempts_given_back int '$.AttemptsGivenBack') AS v
                    ON d.id = v.id
                WHERE d.lease_owner = {leaseOwner}
            """, cancellationToken)
            .ConfigureAwait(false);
    }
}