using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Coglatas.Infrastructure.Persistence.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261129000000_BindSessionsToAccountGeneration")]
public sealed class BindSessionsToAccountGeneration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>("SessionGeneration", "users", type: "uuid", nullable: false, defaultValue: Guid.Empty);
        migrationBuilder.AddColumn<Guid>("AccountGeneration", "sessions", type: "uuid", nullable: false, defaultValue: Guid.Empty);

        // Existing sessions cannot establish which account state authorized issuance.
        migrationBuilder.Sql("""
            UPDATE sessions SET "RevokedAt" = CURRENT_TIMESTAMP
            WHERE "RevokedAt" IS NULL AND "ExpiresAt" > CURRENT_TIMESTAMP;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn("AccountGeneration", "sessions");
        migrationBuilder.DropColumn("SessionGeneration", "users");
    }
}
