using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Handball.Belgium.RefTestManagement.Migrations.SQLite.Migrations;

/// <inheritdoc />
public partial class _20261221233323_AddOperationReceipts : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "OperationReceipts",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", unicode: false, maxLength: 64, nullable: false),
                Fingerprint = table.Column<string>(type: "TEXT", unicode: false, maxLength: 64, nullable: false),
                ExpiresAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                Outcome = table.Column<string>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_OperationReceipts", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_OperationReceipts_ExpiresAt",
            table: "OperationReceipts",
            column: "ExpiresAt");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "OperationReceipts");
    }
}
