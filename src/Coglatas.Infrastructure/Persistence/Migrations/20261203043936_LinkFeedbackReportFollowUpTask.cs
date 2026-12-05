using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Coglatas.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class LinkFeedbackReportFollowUpTask : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "FollowUpTaskId",
                table: "feedback_report_cases",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_feedback_report_cases_FollowUpTaskId",
                table: "feedback_report_cases",
                column: "FollowUpTaskId");

            migrationBuilder.AddForeignKey(
                name: "FK_feedback_report_cases_task_items_FollowUpTaskId",
                table: "feedback_report_cases",
                column: "FollowUpTaskId",
                principalTable: "task_items",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_feedback_report_cases_task_items_FollowUpTaskId",
                table: "feedback_report_cases");

            migrationBuilder.DropIndex(
                name: "IX_feedback_report_cases_FollowUpTaskId",
                table: "feedback_report_cases");

            migrationBuilder.DropColumn(
                name: "FollowUpTaskId",
                table: "feedback_report_cases");
        }
    }
}
