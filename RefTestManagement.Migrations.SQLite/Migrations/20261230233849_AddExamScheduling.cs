using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Handball.Belgium.RefTestManagement.Migrations.SQLite.Migrations;

/// <inheritdoc />
public partial class _20261230233849_AddExamScheduling : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>(
            name: "InvitationAtUtc",
            table: "RefTests",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "ScheduleRevision",
            table: "RefTests",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ScheduleTimeZoneId",
            table: "RefTests",
            type: "TEXT",
            maxLength: 128,
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "ScheduleValiditySeconds",
            table: "RefTests",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ScheduledInvitationMode",
            table: "RefTests",
            type: "TEXT",
            maxLength: 32,
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "StartBeforeUtc",
            table: "RefTests",
            type: "TEXT",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_RefTests_Status_IsAnonymized_StartBeforeUtc",
            table: "RefTests",
            columns: new[] { "Status", "IsAnonymized", "StartBeforeUtc" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_RefTests_Status_IsAnonymized_StartBeforeUtc",
            table: "RefTests");

        migrationBuilder.DropColumn(
            name: "InvitationAtUtc",
            table: "RefTests");

        migrationBuilder.DropColumn(
            name: "ScheduleRevision",
            table: "RefTests");

        migrationBuilder.DropColumn(
            name: "ScheduleTimeZoneId",
            table: "RefTests");

        migrationBuilder.DropColumn(
            name: "ScheduleValiditySeconds",
            table: "RefTests");

        migrationBuilder.DropColumn(
            name: "ScheduledInvitationMode",
            table: "RefTests");

        migrationBuilder.DropColumn(
            name: "StartBeforeUtc",
            table: "RefTests");
    }
}
