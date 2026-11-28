using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Coglatas.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSurveyResponseCapacity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "AcceptedResponseCount",
                table: "survey_targets",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<bool>(
                name: "ResponseCapacityHistoryReconciled",
                table: "survey_targets",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<long>(
                name: "ResponseLimit",
                table: "survey_targets",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "AcceptedResponseCount",
                table: "survey_campaigns",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<bool>(
                name: "ResponseCapacityHistoryReconciled",
                table: "survey_campaigns",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<long>(
                name: "ResponseLimit",
                table: "survey_campaigns",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_survey_targets_response_capacity",
                table: "survey_targets",
                sql: "\"AcceptedResponseCount\" >= 0 AND\n(\"ResponseLimit\" IS NULL OR (\"ResponseLimit\" BETWEEN 0 AND 9007199254740991 AND \"ResponseCapacityHistoryReconciled\"))");

            migrationBuilder.AddCheckConstraint(
                name: "CK_survey_campaigns_response_capacity",
                table: "survey_campaigns",
                sql: "\"AcceptedResponseCount\" >= 0 AND\n(\"ResponseLimit\" IS NULL OR (\"ResponseLimit\" BETWEEN 0 AND 9007199254740991 AND \"ResponseCapacityHistoryReconciled\"))");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_survey_targets_response_capacity",
                table: "survey_targets");

            migrationBuilder.DropCheckConstraint(
                name: "CK_survey_campaigns_response_capacity",
                table: "survey_campaigns");

            migrationBuilder.DropColumn(
                name: "AcceptedResponseCount",
                table: "survey_targets");

            migrationBuilder.DropColumn(
                name: "ResponseCapacityHistoryReconciled",
                table: "survey_targets");

            migrationBuilder.DropColumn(
                name: "ResponseLimit",
                table: "survey_targets");

            migrationBuilder.DropColumn(
                name: "AcceptedResponseCount",
                table: "survey_campaigns");

            migrationBuilder.DropColumn(
                name: "ResponseCapacityHistoryReconciled",
                table: "survey_campaigns");

            migrationBuilder.DropColumn(
                name: "ResponseLimit",
                table: "survey_campaigns");
        }
    }
}
