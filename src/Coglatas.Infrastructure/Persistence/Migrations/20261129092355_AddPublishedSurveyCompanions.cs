using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Coglatas.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPublishedSurveyCompanions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AppearanceSnapshotJson",
                table: "published_survey_schemas",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "BranchSnapshotJson",
                table: "published_survey_schemas",
                type: "text",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_published_survey_schemas_appearance_bytes",
                table: "published_survey_schemas",
                sql: " \"AppearanceSnapshotJson\" IS NULL OR octet_length(\"AppearanceSnapshotJson\") BETWEEN 1 AND 8192 ");

            migrationBuilder.AddCheckConstraint(
                name: "CK_published_survey_schemas_branch_bytes",
                table: "published_survey_schemas",
                sql: " \"BranchSnapshotJson\" IS NULL OR octet_length(\"BranchSnapshotJson\") BETWEEN 1 AND 65536 ");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_published_survey_schemas_appearance_bytes",
                table: "published_survey_schemas");

            migrationBuilder.DropCheckConstraint(
                name: "CK_published_survey_schemas_branch_bytes",
                table: "published_survey_schemas");

            migrationBuilder.DropColumn(
                name: "AppearanceSnapshotJson",
                table: "published_survey_schemas");

            migrationBuilder.DropColumn(
                name: "BranchSnapshotJson",
                table: "published_survey_schemas");
        }
    }
}
