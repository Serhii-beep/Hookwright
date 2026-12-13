using System.Text.Json;

using Hookwright.Core.Deliveries;
using Hookwright.Core.Storage;
using Hookwright.EntityFrameworkCore.Stores;

using Microsoft.EntityFrameworkCore;

namespace Hookwright.Sqlite;

/// <summary>
/// The SQLite claim.
/// </summary>
/// <remarks>
/// The two indexes over partitions each cover a delivery only while it is in certain states, and
/// SQLite uses such an index only where it can read those states in the statement. So the
/// statements that rely on them name the states by number: 0 is pending, 1 in flight and 6
/// blocked. And they join with <c>CROSS JOIN</c>, which holds SQLite to the order the tables are
/// written in.
/// </remarks>
public sealed class SqliteDeliveryLeaseStore : EfDeliveryLeaseStore
{
    private static readonly IComparer<Guid> StoredOrder = Comparer<Guid>.Create(
        (left, right) => string.CompareOrdinal(Stored(left), Stored(right)));

    /// <summary>
    /// Creates the store.
    /// </summary>
    public SqliteDeliveryLeaseStore(DbContext context)
        : base(context)
    {

    }

    /// <inheritdoc />
    protected override IComparer<Guid> EndpointOrder => StoredOrder;

    /// <inheritdoc />
    public override async Task<int> UnblockAsync(CancellationToken cancellationToken)
    {
        return await Context.Database
            .ExecuteSqlAsync($"""
                UPDATE hookwright_deliveries AS blocked
                SET state = {(short)DeliveryState.Pending}
                WHERE blocked.state = {(short)DeliveryState.Blocked}
                    AND blocked.id = (
                        SELECT first.id
                        FROM hookwright_deliveries AS first
                        WHERE first.endpoint_id = blocked.endpoint_id
                            AND first.partition_key = blocked.partition_key
                            AND first.state IN (0, 1, 6)
                        ORDER BY first.created_at, first.id
                        LIMIT 1)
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
        long dueBy = now.UtcDateTime.Ticks;
        long expiresAt = leaseExpiresAt.UtcDateTime.Ticks;
        string limits = JsonSerializer.Serialize(
            round.Limits.ToDictionary(limit => Stored(limit.Key.Value), limit => limit.Value));

        return await Context.Database
            .SqlQuery<TakenDelivery>($"""
                WITH RECURSIVE lane(endpoint_id) AS NOT MATERIALIZED (
                    SELECT (
                        SELECT d.endpoint_id
                        FROM hookwright_deliveries AS d
                        WHERE d.state = {(short)DeliveryState.Pending}
                            AND d.endpoint_id > {after}
                            AND d.endpoint_id <= {upTo}
                        ORDER BY d.endpoint_id
                        LIMIT 1)
                    UNION ALL
                    SELECT (
                        SELECT d.endpoint_id
                        FROM hookwright_deliveries AS d
                        WHERE d.state = {(short)DeliveryState.Pending}
                            AND d.endpoint_id > lane.endpoint_id
                            AND d.endpoint_id <= {upTo}
                        ORDER BY d.endpoint_id
                        LIMIT 1)
                    FROM lane
                    WHERE lane.endpoint_id IS NOT NULL),
                turn(endpoint_id, most) AS (
                    SELECT lane.endpoint_id, COALESCE(
                        (SELECT limited.value FROM json_each({limits}) AS limited WHERE limited.key = lane.endpoint_id),
                        {round.PerEndpoint})
                    FROM lane
                    WHERE lane.endpoint_id IS NOT NULL)
                UPDATE hookwright_deliveries
                SET state = CASE WHEN due.blocked THEN {(short)DeliveryState.Blocked} ELSE {(short)DeliveryState.InFlight} END,
                    lease_owner = CASE WHEN due.blocked THEN NULL ELSE {leaseOwner} END,
                    lease_expires_at = CASE WHEN due.blocked THEN NULL ELSE {expiresAt} END,
                    attempt_count = attempt_count + CASE WHEN due.blocked THEN 0 ELSE 1 END
                FROM (
                    SELECT taken.id,
                        taken.partition_key IS NOT NULL AND taken.id <> (
                            SELECT first.id
                            FROM hookwright_deliveries AS first
                            WHERE first.endpoint_id = taken.endpoint_id
                                AND first.partition_key = taken.partition_key
                                AND first.state IN (0, 1, 6)
                            ORDER BY first.created_at, first.id
                            LIMIT 1) AS blocked
                    FROM turn
                    CROSS JOIN hookwright_deliveries AS taken
                    WHERE turn.most > 0
                        AND taken.id IN (
                            SELECT ranked.id
                            FROM (
                                SELECT oldest.id, ROW_NUMBER() OVER (ORDER BY oldest.next_attempt_at) AS position
                                FROM (
                                    SELECT d.id, d.next_attempt_at
                                    FROM hookwright_deliveries AS d
                                    WHERE d.state = {(short)DeliveryState.Pending}
                                        AND d.endpoint_id = turn.endpoint_id
                                        AND d.next_attempt_at <= {dueBy}
                                    ORDER BY d.next_attempt_at
                                    LIMIT {round.PerEndpoint}) AS oldest) AS ranked
                            WHERE ranked.position <= turn.most)
                    LIMIT {count}) AS due
                WHERE hookwright_deliveries.id = due.id
                RETURNING id AS "Id", endpoint_id AS "EndpointId", state = {(short)DeliveryState.Blocked} AS "Blocked"
                """)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

    }

    /// <inheritdoc />
    protected override async Task BlockBehindAsync(IReadOnlyList<Guid> blocked, CancellationToken cancellationToken)
    {
        string ids = JsonSerializer.Serialize(blocked.Select(Stored));

        await Context.Database
            .ExecuteSqlAsync($"""
                UPDATE hookwright_deliveries
                SET state = {(short)DeliveryState.Blocked}
                WHERE id IN (
                    SELECT waiting.id
                    FROM json_each({ids}) AS listed
                    CROSS JOIN hookwright_deliveries AS known
                    CROSS JOIN hookwright_deliveries AS waiting
                    WHERE known.id = listed.value
                        AND waiting.endpoint_id = known.endpoint_id
                        AND waiting.partition_key = known.partition_key
                        AND waiting.created_at > known.created_at
                        AND waiting.state = 0
                    LIMIT {BlockedAtOnce})
                """, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async Task<int> UnblockNextAsync(IReadOnlyList<Guid> known, CancellationToken cancellationToken)
    {
        string ids = JsonSerializer.Serialize(known.Select(Stored));

        return await Context.Database
            .ExecuteSqlAsync($"""
                UPDATE hookwright_deliveries
                SET state = {(short)DeliveryState.Pending}
                WHERE id IN (
                    SELECT next.id
                    FROM json_each({ids}) AS listed
                    CROSS JOIN hookwright_deliveries AS known
                    CROSS JOIN hookwright_deliveries AS next
                    WHERE known.id = listed.value
                        AND next.id = (
                            SELECT first.id
                            FROM hookwright_deliveries AS first
                            WHERE first.endpoint_id = known.endpoint_id
                                AND first.partition_key = known.partition_key
                                AND first.state IN (0, 1, 6)
                            ORDER BY first.created_at, first.id
                            LIMIT 1)
                        AND next.state = {(short)DeliveryState.Blocked})
                """, cancellationToken)
            .ConfigureAwait(false);
    }

    private static string Stored(Guid id)
    {
        return id.ToString().ToUpperInvariant();
    }
}