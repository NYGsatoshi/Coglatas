using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Coglatas.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class FenceAqResponseCapacityWriters : Migration
    {
        private const string OriginalRange = "\"ResponseLimit\" BETWEEN 0 AND 9007199254740991";
        private const string PortableRange = "\"ResponseLimit\" >= 0 AND \"ResponseLimit\" <= 9007199254740991";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE public.survey_campaigns, public.survey_targets, public.form_submissions IN ACCESS EXCLUSIVE MODE;
                """);
            ReplaceCapacityChecks(migrationBuilder, PortableRange);
            migrationBuilder.AddColumn<bool>(
                name: "ResponseCapacityAccounted",
                table: "form_submissions",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddCheckConstraint(
                name: "CK_form_submissions_response_capacity_scope",
                table: "form_submissions",
                sql: "\"SurveyTargetId\" IS NOT NULL OR NOT \"ResponseCapacityAccounted\"");

            migrationBuilder.Sql(AqResponseCapacityCutoverSql.InstallFence);
            migrationBuilder.Sql(AqResponseCapacityCutoverSql.InstallReconciliation(maintenanceSchema: false));
            migrationBuilder.Sql(AqResponseCapacityCutoverSql.RevokePublicReconciliation);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(AqResponseCapacityCutoverSql.Remove);
            migrationBuilder.DropCheckConstraint(
                name: "CK_form_submissions_response_capacity_scope",
                table: "form_submissions");

            migrationBuilder.DropColumn(
                name: "ResponseCapacityAccounted",
                table: "form_submissions");
            ReplaceCapacityChecks(migrationBuilder, OriginalRange);
        }

        private static void ReplaceCapacityChecks(MigrationBuilder migrationBuilder, string limitRange)
        {
            // PostgreSQL expands BETWEEN into a nested conjunction on its
            // first parse. Explicit comparisons preserve a logical round trip.
            foreach (var table in new[] { "survey_campaigns", "survey_targets" })
            {
                var constraint = $"CK_{table}_response_capacity";
                migrationBuilder.DropCheckConstraint(constraint, table);
                migrationBuilder.AddCheckConstraint(constraint, table,
                    $"""
                    "AcceptedResponseCount" >= 0 AND
                    ("ResponseLimit" IS NULL OR ({limitRange} AND "ResponseCapacityHistoryReconciled"))
                    """);
            }
        }
    }
}
