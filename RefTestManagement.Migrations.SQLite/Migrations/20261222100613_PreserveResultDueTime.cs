using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Handball.Belgium.RefTestManagement.Migrations.SQLite.Migrations;

/// <inheritdoc />
public partial class _20261222100613_PreserveResultDueTime : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>(
            name: "AutomaticResultDueAt",
            table: "RefTests",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "ResultScheduleKnown",
            table: "RefTests",
            type: "INTEGER",
            nullable: false,
            defaultValue: false);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "AutomaticResultDueAt",
            table: "RefTests");

        migrationBuilder.DropColumn(
            name: "ResultScheduleKnown",
            table: "RefTests");
    }
}
