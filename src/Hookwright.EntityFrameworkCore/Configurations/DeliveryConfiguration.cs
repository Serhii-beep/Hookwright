using Hookwright.Core.Deliveries;
using Hookwright.Core.Endpoints;
using Hookwright.Core.Events;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Hookwright.EntityFrameworkCore.Configurations;

internal sealed class DeliveryConfiguration : IEntityTypeConfiguration<Delivery>
{
    public void Configure(EntityTypeBuilder<Delivery> builder)
    {
        builder.ToTable(HookwrightTables.Deliveries);

        builder.HasKey(d => d.Id);

        builder.Property(d => d.EventId);
        builder.Property(d => d.EndpointId);
        builder.Property(d => d.CreatedAt);

        builder.Property(d => d.PartitionKey)
            .HasMaxLength(WebhookEvent.MaxPartitionKeyLength);

        builder.Property(d => d.LeaseOwner)
            .HasMaxLength(Delivery.MaxLeaseOwnerLength);

        builder.Ignore(d => d.IsTerminal);

        builder.HasIndex(d => new { d.State, d.EndpointId, d.NextAttemptAt })
            .HasDatabaseName($"ix_{HookwrightTables.Deliveries}_state_endpoint_id_next_attempt_at");

        // A partition's unfinished deliveries, oldest first.
        builder.HasIndex(d => new { d.EndpointId, d.PartitionKey, d.CreatedAt, d.Id })
            .HasFilter("partition_key IS NOT NULL AND state IN (0, 1, 6)")
            .HasDatabaseName($"ix_{HookwrightTables.Deliveries}_partition_unfinished");

        // A partition's deliveires still in the queue, oldest first.
        builder.HasIndex(d => new { d.EndpointId, d.PartitionKey, d.CreatedAt })
            .HasFilter("partition_key IS NOT NULL AND state = 0")
            .HasDatabaseName($"ix_{HookwrightTables.Deliveries}_partition_pending");

        builder.HasIndex(d => new { d.EndpointId, d.CreatedAt })
            .IsDescending(false, true)
            .HasDatabaseName($"ix_{HookwrightTables.Deliveries}_endpoint_id_created_at");

        builder.HasIndex(d => d.EventId)
            .HasDatabaseName($"ix_{HookwrightTables.Deliveries}_event_id");

        builder.HasIndex(d => d.CompletedAt)
            .HasDatabaseName($"ix_{HookwrightTables.Deliveries}_completed_at");

        builder.HasOne<WebhookEvent>()
            .WithMany()
            .HasForeignKey(d => d.EventId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<WebhookEndpoint>()
            .WithMany()
            .HasForeignKey(d => d.EndpointId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}