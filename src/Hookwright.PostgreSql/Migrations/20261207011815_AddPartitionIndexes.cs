using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Hookwright.PostgreSql.Migrations;

/// <inheritdoc />
public partial class AddPartitionIndexes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "ix_hookwright_deliveries_partition_pending",
            table: "hookwright_deliveries",
            columns: ["endpoint_id", "partition_key", "created_at"],
            filter: "partition_key IS NOT NULL AND state = 0");

        migrationBuilder.CreateIndex(
            name: "ix_hookwright_deliveries_partition_unfinished",
            table: "hookwright_deliveries",
            columns: ["endpoint_id", "partition_key", "created_at", "id"],
            filter: "partition_key IS NOT NULL AND state IN (0, 1, 6)");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "ix_hookwright_deliveries_partition_pending",
            table: "hookwright_deliveries");

        migrationBuilder.DropIndex(
            name: "ix_hookwright_deliveries_partition_unfinished",
            table: "hookwright_deliveries");
    }
}