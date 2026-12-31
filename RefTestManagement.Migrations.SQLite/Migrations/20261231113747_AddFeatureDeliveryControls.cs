using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Handball.Belgium.RefTestManagement.Migrations.SQLite.Migrations;

/// <inheritdoc />
public partial class _20261231113747_AddFeatureDeliveryControls : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "Disposition",
            table: "Jobs",
            type: "TEXT",
            maxLength: 32,
            nullable: false,
            defaultValue: "None");

        migrationBuilder.AddColumn<DateTime>(
            name: "HeldUntil",
            table: "Jobs",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ProtectedRecipientKey",
            table: "Jobs",
            type: "TEXT",
            maxLength: 1024,
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "LastReportPauseRevision",
            table: "ApplicationSettings",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0L);

        migrationBuilder.CreateTable(
            name: "MailDispatchReceipts",
            columns: table => new
            {
                JobId = table.Column<Guid>(type: "TEXT", nullable: false),
                Slot = table.Column<string>(type: "TEXT", unicode: false, maxLength: 64, nullable: false),
                State = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                Version = table.Column<long>(type: "INTEGER", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_MailDispatchReceipts", x => new { x.JobId, x.Slot });
                table.ForeignKey(
                    name: "FK_MailDispatchReceipts_Jobs_JobId",
                    column: x => x.JobId,
                    principalTable: "Jobs",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "MailDispatchReceipts");

        migrationBuilder.DropColumn(
            name: "Disposition",
            table: "Jobs");

        migrationBuilder.DropColumn(
            name: "HeldUntil",
            table: "Jobs");

        migrationBuilder.DropColumn(
            name: "ProtectedRecipientKey",
            table: "Jobs");

        migrationBuilder.DropColumn(
            name: "LastReportPauseRevision",
            table: "ApplicationSettings");
    }
}
