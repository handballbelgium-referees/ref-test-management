using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Handball.Belgium.RefTestManagement.Migrations.PostgreSQL.Migrations;

/// <inheritdoc />
public partial class _20261222124333_CoalesceActiveExpirations : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "ActiveExpirationKey",
            table: "Jobs",
            type: "character varying(64)",
            maxLength: 64,
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_Jobs_ActiveExpirationKey",
            table: "Jobs",
            column: "ActiveExpirationKey",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Jobs_ActiveExpirationKey",
            table: "Jobs");

        migrationBuilder.DropColumn(
            name: "ActiveExpirationKey",
            table: "Jobs");
    }
}
