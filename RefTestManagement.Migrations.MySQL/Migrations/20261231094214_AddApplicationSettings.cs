using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Handball.Belgium.RefTestManagement.Migrations.MySQL.Migrations;

/// <inheritdoc />
public partial class _20261231094214_AddApplicationSettings : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ApplicationSettings",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "char(36)", nullable: false),
                Revision = table.Column<long>(type: "bigint", nullable: false),
                FormatVersion = table.Column<int>(type: "int", nullable: false),
                Payload = table.Column<string>(type: "varchar(4000)", maxLength: 4000, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ApplicationSettings", x => x.Id);
            })
            .Annotation("MySQL:Charset", "utf8mb4");

        migrationBuilder.CreateTable(
            name: "SettingsHostObservations",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "char(36)", nullable: false),
                Role = table.Column<string>(type: "varchar(8)", maxLength: 8, nullable: false),
                BaselineMarker = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false),
                CatalogVersion = table.Column<int>(type: "int", nullable: false),
                PollingIntervalSeconds = table.Column<int>(type: "int", nullable: false),
                BatchSize = table.Column<int>(type: "int", nullable: false),
                LastSeenUtc = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                MatchedSinceUtc = table.Column<DateTime>(type: "datetime(6)", nullable: true),
                ObservedRevision = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_SettingsHostObservations", x => x.Id);
            })
            .Annotation("MySQL:Charset", "utf8mb4");

        migrationBuilder.CreateIndex(
            name: "IX_SettingsHostObservations_LastSeenUtc",
            table: "SettingsHostObservations",
            column: "LastSeenUtc");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "ApplicationSettings");

        migrationBuilder.DropTable(
            name: "SettingsHostObservations");
    }
}
