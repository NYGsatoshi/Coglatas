using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Coglatas.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSurveyQuestionDrafts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "survey_question_drafts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    FormDefinitionId = table.Column<Guid>(type: "uuid", nullable: true),
                    SurveyTargetId = table.Column<Guid>(type: "uuid", nullable: true),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    QuestionsJson = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_survey_question_drafts", x => x.Id);
                    table.CheckConstraint("CK_survey_question_drafts_owner", "num_nonnulls(\"FormDefinitionId\", \"SurveyTargetId\") = 1");
                    table.CheckConstraint("CK_survey_question_drafts_revision", "\"Revision\" >= 0");
                    table.ForeignKey(
                        name: "FK_survey_question_drafts_form_definitions_FormDefinitionId_Te~",
                        columns: x => new { x.FormDefinitionId, x.TenantId },
                        principalTable: "form_definitions",
                        principalColumns: new[] { "Id", "TenantId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_survey_question_drafts_survey_targets_SurveyTargetId_Tenant~",
                        columns: x => new { x.SurveyTargetId, x.TenantId },
                        principalTable: "survey_targets",
                        principalColumns: new[] { "Id", "TenantId" },
                        onDelete: ReferentialAction.Restrict);
                });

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

            migrationBuilder.CreateIndex(
                name: "IX_survey_question_drafts_TenantId",
                table: "survey_question_drafts",
                column: "TenantId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "survey_question_drafts");
        }
    }
}
