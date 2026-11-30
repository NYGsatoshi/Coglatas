using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Coglatas.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ArchiveSurveyQuestionDrafts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_survey_question_drafts_FormDefinitionId_TenantId",
                table: "survey_question_drafts");

            migrationBuilder.DropIndex(
                name: "IX_survey_question_drafts_SurveyTargetId_TenantId",
                table: "survey_question_drafts");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ArchivedAtUtc",
                table: "survey_question_drafts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_survey_question_drafts_FormDefinitionId_TenantId",
                table: "survey_question_drafts",
                columns: new[] { "FormDefinitionId", "TenantId" },
                unique: true,
                filter: "\"FormDefinitionId\" IS NOT NULL AND \"ArchivedAtUtc\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_survey_question_drafts_SurveyTargetId_TenantId",
                table: "survey_question_drafts",
                columns: new[] { "SurveyTargetId", "TenantId" },
                unique: true,
                filter: "\"SurveyTargetId\" IS NOT NULL AND \"ArchivedAtUtc\" IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $archive_rollback$
                BEGIN
                    IF EXISTS (SELECT 1 FROM survey_question_drafts WHERE "ArchivedAtUtc" IS NOT NULL) THEN
                        RAISE EXCEPTION 'Cannot downgrade AQ drafts while retained draft archives exist.';
                    END IF;
                END;
                $archive_rollback$;
                """);

            migrationBuilder.DropIndex(
                name: "IX_survey_question_drafts_FormDefinitionId_TenantId",
                table: "survey_question_drafts");

            migrationBuilder.DropIndex(
                name: "IX_survey_question_drafts_SurveyTargetId_TenantId",
                table: "survey_question_drafts");

            migrationBuilder.DropColumn(
                name: "ArchivedAtUtc",
                table: "survey_question_drafts");

            migrationBuilder.CreateIndex(
                name: "IX_survey_question_drafts_FormDefinitionId_TenantId",
                table: "survey_question_drafts",
                columns: new[] { "FormDefinitionId", "TenantId" },
                unique: true,
                filter: "\"FormDefinitionId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_survey_question_drafts_SurveyTargetId_TenantId",
                table: "survey_question_drafts",
                columns: new[] { "SurveyTargetId", "TenantId" },
                unique: true,
                filter: "\"SurveyTargetId\" IS NOT NULL");
        }
    }
}
