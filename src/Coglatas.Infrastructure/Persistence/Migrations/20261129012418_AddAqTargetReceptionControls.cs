using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Coglatas.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddAqTargetReceptionControls : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // A newly owned schema has no public usage by default. The owner
            // restriction therefore survives a logical restore without ACLs.
            migrationBuilder.Sql("""
                DROP FUNCTION public.aq_reconcile_response_capacity(uuid, uuid, jsonb);
                CREATE SCHEMA aq_maintenance;
                """);
            migrationBuilder.Sql(AqResponseCapacityCutoverSql.InstallReconciliation(maintenanceSchema: true));

            migrationBuilder.AddColumn<bool>(
                name: "ReceptionStopped",
                table: "survey_targets",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "RequiresConfirmation",
                table: "survey_targets",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ReceptionStopped",
                table: "survey_targets");

            migrationBuilder.DropColumn(
                name: "RequiresConfirmation",
                table: "survey_targets");

            migrationBuilder.Sql("""
                DROP FUNCTION aq_maintenance.aq_reconcile_response_capacity(uuid, uuid, jsonb);
                DROP SCHEMA aq_maintenance;
                """);
            migrationBuilder.Sql(AqResponseCapacityCutoverSql.InstallReconciliation(maintenanceSchema: false));
            migrationBuilder.Sql(AqResponseCapacityCutoverSql.RevokePublicReconciliation);
        }
    }
}
