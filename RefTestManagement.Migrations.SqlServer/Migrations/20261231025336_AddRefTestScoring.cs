using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Handball.Belgium.RefTestManagement.Migrations.SqlServer.Migrations;

/// <inheritdoc />
public partial class _20261231025336_AddRefTestScoring : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "CompletionId",
            table: "RefTests",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "Passed",
            table: "RefTests",
            type: "bit",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ScoringPolicy",
            table: "RefTests",
            type: "nvarchar(max)",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "CompletionId",
            table: "RefTests");

        migrationBuilder.DropColumn(
            name: "Passed",
            table: "RefTests");

        migrationBuilder.DropColumn(
            name: "ScoringPolicy",
            table: "RefTests");
    }
}
