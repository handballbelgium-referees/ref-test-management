using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Handball.Belgium.RefTestManagement.Migrations.PostgreSQL.Migrations;

/// <inheritdoc />
public partial class _20261231113750_AddFeatureDeliveryControls : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "Disposition",
            table: "Jobs",
            type: "character varying(32)",
            maxLength: 32,
            nullable: false,
            defaultValue: "None");

        migrationBuilder.AddColumn<DateTime>(
            name: "HeldUntil",
            table: "Jobs",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ProtectedRecipientKey",
            table: "Jobs",
            type: "character varying(1024)",
            maxLength: 1024,
            nullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "Payload",
            table: "ApplicationSettings",
            type: "character varying(8192)",
            maxLength: 8192,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(4000)",
            oldMaxLength: 4000);

        migrationBuilder.AddColumn<long>(
            name: "LastReportPauseRevision",
            table: "ApplicationSettings",
            type: "bigint",
            nullable: false,
            defaultValue: 0L);

        migrationBuilder.CreateTable(
            name: "MailDispatchReceipts",
            columns: table => new
            {
                JobId = table.Column<Guid>(type: "uuid", nullable: false),
                Slot = table.Column<string>(type: "character varying(64)", unicode: false, maxLength: 64, nullable: false),
                State = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                Version = table.Column<long>(type: "bigint", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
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

        migrationBuilder.AlterColumn<string>(
            name: "Payload",
            table: "ApplicationSettings",
            type: "character varying(4000)",
            maxLength: 4000,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(8192)",
            oldMaxLength: 8192);
    }
}
