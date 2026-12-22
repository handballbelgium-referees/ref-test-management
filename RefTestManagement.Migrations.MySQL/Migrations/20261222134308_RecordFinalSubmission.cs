using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Handball.Belgium.RefTestManagement.Migrations.MySQL.Migrations;

/// <inheritdoc />
public partial class _20261222134308_RecordFinalSubmission : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "PendingSubmissionId",
            table: "RefTests",
            type: "char(36)",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "SubmittedAt",
            table: "RefTests",
            type: "datetime(6)",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "PendingSubmissionId",
            table: "RefTests");

        migrationBuilder.DropColumn(
            name: "SubmittedAt",
            table: "RefTests");
    }
}
